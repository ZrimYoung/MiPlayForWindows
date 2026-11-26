# Windows 多声道 PCM 探针

独立的 Windows 11 x64 命令行工具。它从指定的录音端点读取原生 PCM，可选地在指定播放端点独占播放一组低音量测试信号。它使用现有音频端点，运行期间无需更改默认设备、音量或静音。

## 构建和端点清单

需要 .NET 10 SDK。从仓库根目录运行。

```powershell
$project = 'tests/probes/WindowsMultichannelCapture/WindowsMultichannelCapture.csproj'
dotnet build $project -c Release
$probe = 'tests/probes/WindowsMultichannelCapture/bin/Release/net10.0-windows10.0.22000.0/win-x64/WindowsMultichannelCapture.exe'
& $probe self-test
& $probe list
```

`list` 输出活动播放端、录音端的名称、ID 与共享混音格式。虚拟线两端的名称可能相同，应按 `dataFlow` 区分，并复制完整 ID。请只选已确认属于同一根虚拟线的端点。播放期间避免让其他应用向这根线送音。

## 独占播放验证

```powershell
& $probe synthetic --render '<播放端 ID>' --capture '<配对录音端 ID>' `
  --layout '5.1' --sample-rate 48000 --bits 16 --seconds 3 --capture-mode exclusive `
  --wav 'artifacts/windows-pcm/5.1.wav' --report 'artifacts/windows-pcm/5.1.json'
```

先跑 `stereo` 对照，再验证 `5.1`（后置声道）、`5.1-side`（侧置声道）或 `7.1`。播放端始终请求独占模式和显式声道掩码。默认 `--capture-mode shared` 会保留录音端点实际的共享混音格式。设置 `exclusive` 会在独立的录音端点请求同一格式。

每个声道使用不同频率，峰值约 −24 dBFS。通过要求播放和录音有重叠，实际录音布局匹配，且每个声道的对应标记满足幅度和隔离阈值。标记至少 −45 dBFS，最强的其他声道标记低于该标记 30 dB 或更多。这是对指定测试信号的映射与隔离验证。JSON 另记录实际格式、驱动报告的断流及时间戳错误、探针缓冲丢失，以及打开失败发生的阶段与 HRESULT。WAV 保留实际录音格式和驱动提供的声道掩码。

独立声道通过不代表驱动逐样本透传。共享模式可能进行转换，部分驱动还会对独占客户端执行内部格式转换。名义 7.1 端点若只交付立体声，不通过多声道验证。

## 外部播放器录音

让 QQ 音乐选用虚拟线的播放端，再运行有明确时限的配对录音。若共享录音端仍输出立体声，可以用 `--exclusive-capture --layout` 显式请求 48 kHz、16 位 PCM 和指定声道掩码。以下命令只保存 JSON 指标，录音缓冲在分析后清除。

```powershell
& $probe capture --capture '<配对录音端 ID>' --seconds 5 `
  --exclusive-capture --layout '7.1' --metrics-only --report 'artifacts/windows-pcm/qq-metrics.json'
```

需要保存 WAV 时，以 `--wav` 和文件路径代替 `--metrics-only`。以下示例使用录音端的共享混音格式。

```powershell
& $probe capture --capture '<配对录音端 ID>' --seconds 5 `
  --wav 'artifacts/windows-pcm/qq.wav' --report 'artifacts/windows-pcm/qq.json'
```

报告包含各声道峰值、均方根和剪切。外部播放器、播放格式与播放共享模式均记为未知。请只对计划记录的端点使用此模式。它可表明哪些声道有能量，独立声道验证仍以带已知标记的合成测试为准。

`self-test` 在内存中检查 16／24 位 PCM、WAV 声道掩码与长度，以及静音、声道对调、复制声道的判定。它不需要打开音频设备。

退出码 `0` 表示合成验证通过或外部录音已完成，`1` 表示参数或报告文件错误，`2` 表示流、WAV 文件或验证失败，`130` 表示取消。工具拒绝覆盖已有文件。若失败前已收到数据，仍尽量保存所选的输出。

## 实机基线

VAC 4.71 Trial 的 Line 1 默认范围为双声道。使用 VAC Control Panel 将该线的最大声道数设为 8 后，48 kHz、16 位 PCM 的 5.1 后环绕、5.1 侧环绕和 7.1 均通过配对端点的双端独占测试。三个测试均录到全部标记，串音低于 −73 dBc，并且探针未报告断续或丢帧。相同配置下，共享录音端仍输出双声道。测试报告和 WAV 位于测试机器的 `artifacts/windows-multichannel`。
