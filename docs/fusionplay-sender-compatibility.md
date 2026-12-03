# FusionPlay 接收兼容修复

版本：MiPlay Desktop 0.6.7 / build 22；日期：2026-11-24。

用户遇到的 `0x001f must be one parseable, same-sequence device-info payload` 发生在初始化阶段。FusionPlay 返回带 SafetyData 的加密设备信息，旧发送器将密文直接交给旧音箱的明文解析器；解密后还存在设备信息头部方言差异。只跳过这一条错误仍不能完成后续播放。

本轮依据接收端 [FusionPlay 808171a 的 protocol.rs](https://github.com/ZrimYoung/FusionPlay/blob/808171aebdfac7b444c06b8c814922ee6e6b0a9e/src/FusionPlay.MiPlaySdk/src/protocol.rs) 和 [media.rs](https://github.com/ZrimYoung/FusionPlay/blob/808171aebdfac7b444c06b8c814922ee6e6b0a9e/src/FusionPlay.MiPlaySdk/src/media.rs) 核对线协议，复用发送端已有的 C# SafetyData 密码实现。

## 修复范围

| 阶段 | 接收端行为 | 发送端处理 |
| --- | --- | --- |
| 配置选择 | 明文版本 `2.1.5071614`，首次加密回复为 `0x001f / seq 1` | 版本、命令、序号和 AES/CRC 均验证后启用该配置；未知加密版本仍报错 |
| 加解密 | 以实际控制套接字端点派生会话材料，收发分别维持 CBC 状态 | 先统一解密，再交给原有状态机；发送命令统一加密，串行写入；通知也推进各自方向的状态 |
| 设备信息 | 正文为固定 `00 01 55` 值头加字段表 | 仅对该已验证方言重建长度头；字段完整性和重复字段仍由严格解析器验证 |
| 播放来源 | `0x0040` 返回空 `0x0041` | 只消费已登记、同序号且未重复的确认 |
| 播放请求 | 只处理加密 `0x0000`，返回 `0x0001 / seq 14`，正文为五个零 | 验证序号和成功状态，交给播放就绪状态机 |
| 音频回连 | 查询包含 `wfd_audio_codecs_v2` 才开启辅助和音频套接字；能力回复仅有 `15 3 3` 元组 | 在该配置下追加新版能力查询并识别确切元组，继续现有 AAC-LC / 48 kHz / 双声道音频发送，不猜测其它编解码器支持 |
| 就绪判断 | 没有旧音箱的 `first-audiopcm` 控制通知 | 首批音频成功写出后，要求 Open 和启动 SetMediaInfo 均被确认；诊断标记依据为 `openAndMediaContextAcknowledged`，不宣称已验证实际出声 |
| 音量 | `0x000c` 的 `0x000d` 为空，实际音量另通过 type-7 `volume` NOTIFY 报告 | 空确认仅表示接受命令；以通知或匹配的音量查询更新实际值，拒绝超范围或不完整通知 |

普通明文音箱仍走原有命令、能力查询和 `first-audiopcm + state=2` 就绪条件。配置在每次连接上单独选择，多个接收端不会共用密码状态。停止通过现有取消与套接字释放流程结束会话。

本轮没有实现小米电脑管家的新认证，也没有修改接收软件或手机设置。

## 自动验证与边界

- `FusionPlayControlTests` 覆盖明文原样保留、分段读取、双向 CBC 连续状态、独立接收端密码样本、完整性错误、未知版本、格式错误、重复与错序确认、并发写入、取消和状态音量通知。
- `FusionPlaySenderIntegrationTests` 通过真实发送器、打包 FFmpeg 和合成 PCM，在回环地址运行模拟接收端；完成初始化、三路反向 TCP、RTSP、实际 AAC 字节发送、媒体信息、音量、暂停/继续、实时延迟命令及取消释放。模拟接收端故意只发布新版能力且不发送首帧 PCM 通知。
- 共享核心完整回归：1111 项通过，0 失败，0 跳过（包括真实 FFmpeg 编解码和旧音量查询不覆盖较新通知的竞态）；原有明文播放和控制回归保留。另有 Mac 平台 32 项、桌面 1 项及原生音频、媒体／歌词检查通过。
- 这些检查不连接真实音箱、不捕获系统声音、不控制播放器，也不能替代 Windows FusionPlay 端实际出声、连续播放、重新连接及与其它音箱混合投放的验证。上述真机项目仍待确认。
