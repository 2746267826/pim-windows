# Third-party notices / 第三方声明

## Opus encoder and decoder / Opus 编码与解码

The Windows client uses these exact NuGet package versions from the OpusSharp repository commit `90f89905a5c820bcc3759cffc19b28c41bcc929a`. The native payload is `OpusSharp.Natives` 1.6.1.4, whose Windows x64 asset contains libopus 1.6.1. Its SHA-256 is `9d251c8f00377cc0a5f3532be29874b09d7daa07cf0a1850b212e403f5d768f1`.

Windows 客户端使用以下固定 NuGet 包版本，来源为 OpusSharp 仓库提交 `90f89905a5c820bcc3759cffc19b28c41bcc929a`。原生载荷为 `OpusSharp.Natives` 1.6.1.4，其中 Windows x64 文件包含 libopus 1.6.1。其 SHA-256 为 `9d251c8f00377cc0a5f3532be29874b09d7daa07cf0a1850b212e403f5d768f1`。

| Package | Version | License material |
|---|---:|---|
| `OpusSharp` | `1.6.8` | [MIT license](OpusSharp-1.6.8-LICENSE.txt) |
| `OpusSharp.Core` | `1.6.1.4` | [MIT license](OpusSharp.Core-1.6.1.4-LICENSE.txt) |
| `OpusSharp.Natives` | `1.6.1.4` | [Xiph BSD-style license and patent notices](OpusSharp.Natives-1.6.1.4-LICENSE.txt) |

These license files are copied from their corresponding NuGet packages and are included in the Windows publish payload. The Windows payload check requires the managed OpusSharp.Core assembly, the x64 native library, and all three license files. The Opus patent license references are listed in the native package license, including the Xiph.Org Foundation, Microsoft, and Broadcom notices.

这些许可证文件按原样取自相应 NuGet 包，并随 Windows 发布载荷提供。Windows 载荷检查会强制要求 managed `OpusSharp.Core` 程序集、x64 原生库和全部三份许可证文件。原生包许可证列出了 Opus 专利授权信息，包括 Xiph.Org Foundation、Microsoft 和 Broadcom 的声明。
