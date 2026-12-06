# LyricBridge 第三方依赖

本文件只涉及 LyricBridge 软件，不包括壁纸渲染或壁纸资产。

## NAudio 2.2.1

用于读取 Windows 音频会话，采用 MIT 许可证。以下声明来自本项目使用的 NAudio 软件包：

Copyright 2020 Mark Heath

Permission is hereby granted, free of charge, to any person obtaining a copy of this software and associated documentation files (the "Software"), to deal in the Software without restriction, including without limitation the rights to use, copy, modify, merge, publish, distribute, sublicense, and/or sell copies of the Software, and to permit persons to whom the Software is furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY, FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM, OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE SOFTWARE.

## .NET 与 Windows API 组件

自包含版本包含 .NET 8 运行时及 Windows 桌面框架组件，适用各自许可证和第三方声明。工程同时使用 Windows SDK 的 Windows API 投影组件，适用对应软件包中的许可条款。

- [.NET 许可证](https://github.com/dotnet/runtime/blob/main/LICENSE.TXT)
- [.NET 第三方声明](https://github.com/dotnet/runtime/blob/main/THIRD-PARTY-NOTICES.TXT)

构建依赖的实际版本以 `LyricBridge.csproj` 和 NuGet 还原结果为准。本声明不替代各依赖随附的完整许可文件，也不为本项目自身源码指定许可证。
