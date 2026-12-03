#include "MiPlayLocalOutput.h"
#include <AudioToolbox/AudioToolbox.h>
#include <CoreAudio/CoreAudio.h>
#include <algorithm>
#include <cmath>
#include <cstring>
#include <memory>
#include <mutex>
#include <vector>

namespace {
constexpr int SampleRate = 48000;
constexpr int RingFrames = SampleRate * 5;

template <class T> OSStatus ReadDevice(AudioDeviceID device, AudioObjectPropertySelector selector, T &value,
    AudioObjectPropertyScope scope = kAudioObjectPropertyScopeGlobal) {
    AudioObjectPropertyAddress address{selector, scope, kAudioObjectPropertyElementMain};
    UInt32 size = sizeof(T);
    return AudioObjectGetPropertyData(device, &address, 0, nullptr, &size, &value);
}

struct LocalOutput {
    AudioUnit unit = nullptr;
    AudioDeviceID device = kAudioObjectUnknown;
    std::mutex gate;
    std::vector<int16_t> pcm = std::vector<int16_t>(2 * RingFrames);
    std::vector<int64_t> indices = std::vector<int64_t>(RingFrames, -1);
    uint64_t referenceUs = 0;
    double offsetUs = 0;
    double readAt = -1, gain = 0;
    int64_t writeAt = -1;
    int volume = 0;
    ~LocalOutput() {
        if (!unit) return;
        AudioOutputUnitStop(unit);
        AudioUnitUninitialize(unit);
        AudioComponentInstanceDispose(unit);
    }
};

OSStatus Render(void *context, AudioUnitRenderActionFlags *flags, const AudioTimeStamp *when,
    UInt32, UInt32 frames, AudioBufferList *buffers) {
    for (UInt32 i = 0; i < buffers->mNumberBuffers; i++)
        if (auto &buffer = buffers->mBuffers[i]; buffer.mData) std::memset(buffer.mData, 0, buffer.mDataByteSize);
    *flags |= kAudioUnitRenderAction_OutputIsSilence;
    if (buffers->mNumberBuffers != 1 || buffers->mBuffers[0].mNumberChannels != 2 ||
        !buffers->mBuffers[0].mData || buffers->mBuffers[0].mDataByteSize < frames * 2 * sizeof(float) ||
        !(when->mFlags & kAudioTimeStampHostTimeValid)) return noErr;

    auto &output = *static_cast<LocalOutput *>(context);
    std::unique_lock lock(output.gate, std::try_to_lock);
    if (!lock.owns_lock()) return noErr;
    const auto hostUs = AudioConvertHostTimeToNanos(when->mHostTime) / 1000;
    if (!output.referenceUs || hostUs > output.referenceUs + 350000) {
        output.readAt = -1; output.gain = 0;
        return noErr;
    }

    const double wanted = (static_cast<double>(hostUs) - output.offsetUs) * SampleRate / 1000000;
    const auto error = wanted - output.readAt;
    if (output.readAt < 0 || std::abs(error) > SampleRate * .12) {
        output.readAt = wanted;
        output.gain = 0;
    }
    // Follow presentation without repeating or dropping whole callback buffers for small clock errors.
    const auto speed = 1 + std::clamp((wanted - output.readAt) / (SampleRate * .6), -.02, .02);
    const auto targetGain = output.volume / 100.0 / 32768;
    auto *result = static_cast<float *>(buffers->mBuffers[0].mData);
    for (UInt32 frame = 0; frame < frames; ++frame, output.readAt += speed) {
        const auto sample = static_cast<int64_t>(std::floor(output.readAt));
        if (sample < 0) continue;
        const auto slot = sample % RingFrames;
        const auto next = (slot + 1) % RingFrames;
        if (output.indices[slot] != sample || output.indices[next] != sample + 1) {
            output.gain = 0;
            continue;
        }
        const auto fraction = output.readAt - sample;
        output.gain += (targetGain - output.gain) * (1.0 / 160);
        for (int channel = 0; channel < 2; ++channel) {
            const auto a = output.pcm[2 * slot + channel], b = output.pcm[2 * next + channel];
            result[2 * frame + channel] = (a + (b - a) * fraction) * output.gain;
        }
        *flags &= ~kAudioUnitRenderAction_OutputIsSilence;
    }
    return noErr;
}
} // namespace

bool mp_local_transport_supported(uint32_t transport) {
    switch (transport) {
        case kAudioDeviceTransportTypeBuiltIn:
        case kAudioDeviceTransportTypeUSB:
        case kAudioDeviceTransportTypeBluetooth:
        case kAudioDeviceTransportTypeBluetoothLE:
        case kAudioDeviceTransportTypeHDMI:
        case kAudioDeviceTransportTypeDisplayPort:
        case kAudioDeviceTransportTypeThunderbolt:
            return true;
        default: return false;
    }
}

int mp_local_start(const char *uid, void **handle) {
    *handle = nullptr;
    auto name = CFStringCreateWithCString(kCFAllocatorDefault, uid, kCFStringEncodingUTF8);
    if (!name) return -50;
    AudioDeviceID device = kAudioObjectUnknown;
    AudioObjectPropertyAddress address{kAudioHardwarePropertyTranslateUIDToDevice,
        kAudioObjectPropertyScopeGlobal, kAudioObjectPropertyElementMain};
    UInt32 size = sizeof(device);
    auto status = AudioObjectGetPropertyData(kAudioObjectSystemObject, &address, sizeof(name), &name, &size, &device);
    CFRelease(name);
    UInt32 transport = 0;
    if (status || device == kAudioObjectUnknown || ReadDevice(device, kAudioDevicePropertyTransportType, transport) ||
        !mp_local_transport_supported(transport)) return -50;

    auto output = std::make_unique<LocalOutput>();
    output->device = device;
    AudioComponentDescription component{kAudioUnitType_Output, kAudioUnitSubType_HALOutput,
        kAudioUnitManufacturer_Apple, 0, 0};
    const auto hal = AudioComponentFindNext(nullptr, &component);
    if (!hal) return -50;
    status = AudioComponentInstanceNew(hal, &output->unit);
    if (status) return status;
    const UInt32 enable = 1, disable = 0;
    const AudioStreamBasicDescription format{SampleRate, kAudioFormatLinearPCM,
        kAudioFormatFlagsNativeFloatPacked, 8, 1, 8, 2, 32, 0};
    const AURenderCallbackStruct callback{Render, output.get()};
    if ((status = AudioUnitSetProperty(output->unit, kAudioOutputUnitProperty_EnableIO, kAudioUnitScope_Output, 0, &enable, sizeof(enable))) ||
        (status = AudioUnitSetProperty(output->unit, kAudioOutputUnitProperty_EnableIO, kAudioUnitScope_Input, 1, &disable, sizeof(disable))) ||
        (status = AudioUnitSetProperty(output->unit, kAudioOutputUnitProperty_CurrentDevice, kAudioUnitScope_Global, 0, &device, sizeof(device))) ||
        (status = AudioUnitSetProperty(output->unit, kAudioUnitProperty_StreamFormat, kAudioUnitScope_Input, 0, &format, sizeof(format))) ||
        (status = AudioUnitSetProperty(output->unit, kAudioUnitProperty_SetRenderCallback, kAudioUnitScope_Input, 0, &callback, sizeof(callback))) ||
        (status = AudioUnitInitialize(output->unit)) ||
        (status = AudioOutputUnitStart(output->unit))) return status;
    *handle = output.release();
    return 0;
}

void mp_local_stop(void *handle) { delete static_cast<LocalOutput *>(handle); }

int mp_local_alive(void *handle) {
    auto &output = *static_cast<LocalOutput *>(handle);
    UInt32 alive = 0;
    return ReadDevice(output.device, kAudioDevicePropertyDeviceIsAlive, alive) == noErr && alive;
}

void mp_local_clear(void *handle) {
    auto &output = *static_cast<LocalOutput *>(handle);
    std::lock_guard lock(output.gate);
    std::fill(output.indices.begin(), output.indices.end(), -1);
    output.referenceUs = 0; output.readAt = -1; output.writeAt = -1; output.gain = 0;
}

void mp_local_write(void *handle, const int16_t *samples, int frames, uint64_t captureUs,
                    double offsetUs, uint64_t referenceUs, int volume, int trimMs) {
    auto &output = *static_cast<LocalOutput *>(handle);
    std::lock_guard lock(output.gate);
    output.offsetUs = offsetUs + trimMs * 1000;
    output.referenceUs = referenceUs;
    output.volume = volume;
    auto sample = static_cast<int64_t>(std::llround(captureUs * (SampleRate / 1e6)));
    // Snap small timestamp jitter to the previous PCM block's end.
    if (output.writeAt >= 0 && std::abs(output.writeAt - sample) <= SampleRate / 500) sample = output.writeAt;
    for (int frame = 0; frame < frames; ++frame, ++sample) {
        const auto slot = sample % RingFrames;
        output.pcm[2 * slot] = samples[2 * frame];
        output.pcm[2 * slot + 1] = samples[2 * frame + 1];
        output.indices[slot] = sample;
    }
    output.writeAt = sample;
}

#ifdef MIPLAY_BRIDGE_TEST
#include <cassert>
#include <cstdio>

void mp_test_local_output() {
    LocalOutput output;
    constexpr uint64_t captureUs = 1'000'000, hostUs = 2'000'000;
    int16_t pcm[2048];
    std::fill(std::begin(pcm), std::end(pcm), 16384);
    mp_local_write(&output, pcm, 1024, captureUs, 1000000, hostUs, 70, 0);

    float samples[512]{};
    AudioBufferList buffers{1, {{2, sizeof(samples), samples}}};
    AudioTimeStamp stamp{};
    stamp.mFlags = kAudioTimeStampHostTimeValid;
    stamp.mHostTime = AudioConvertNanosToHostTime(hostUs * 1000);
    AudioUnitRenderActionFlags flags = 0;
    Render(&output, &flags, &stamp, 0, 256, &buffers);
    assert(!(flags & kAudioUnitRenderAction_OutputIsSilence));
    assert(samples[510] > .20f && samples[510] < .35f);
    assert(samples[510] == samples[511]);

    stamp.mHostTime = AudioConvertNanosToHostTime((hostUs + 400000) * 1000);
    Render(&output, &flags, &stamp, 0, 256, &buffers);
    assert(flags & kAudioUnitRenderAction_OutputIsSilence);
    assert(samples[510] == 0);
    mp_local_clear(&output);
    assert(output.referenceUs == 0 && output.writeAt == -1);
    assert(!mp_local_transport_supported(kAudioDeviceTransportTypeVirtual));
    assert(!mp_local_transport_supported(kAudioDeviceTransportTypeAggregate));
    std::puts("Local render: stereo timing, gain, stale-clock silence and virtual route rejection PASS");
}
#endif
