# 第三方组件

本项目是非官方桌面客户端，与 DeepSeek、智谱没有隶属关系。

- 协议引擎：[NIyueeE/ds-free-api](https://github.com/NIyueeE/ds-free-api)，v0.5.1，commit `2cb3b90ff3f6d3056d56db2598acb10e44823bb4`，GPL-3.0。使用上游官方 Release 的 Windows x86_64 二进制，未修改。完整对应源码位于 `source/vendor/ds-free-api-v0.5.1-source.tar.gz`（仓库中为 `vendor/`），保留原始版权和许可证。上游关于账号限制的更正说明见其 [v0.5.1 发布页](https://github.com/NIyueeE/ds-free-api/releases/tag/v0.5.1)。
- 桌面外壳（EveProxy）：本项目新增的 C# / WPF / .NET 实现，按根目录 GPL-3.0 许可证发布，源码随包提供。
- 桌面界面组件库：[lepoco/wpfui](https://github.com/lepoco/wpfui)（WPF UI v4.3.0），MIT License，Copyright (c) 2021-2025 Leszek Pomianowski and WPF UI Contributors。相关 MIT 许可证条款与下方 MIT License 相同。
- .NET / Windows Desktop / ASP.NET Core Runtime：Microsoft 与贡献者，主要采用 MIT 许可证。发布包中的 `runtime/` 是未经修改的官方运行时（版本、下载地址与 SHA-512 见 `vendor/runtime-lock.json`），附带各运行时压缩包自带的许可证和第三方声明（`runtime/windowsdesktop-LICENSE.txt`、`runtime/windowsdesktop-ThirdPartyNotices.txt`、`runtime/aspnetcore-LICENSE.txt`、`runtime/aspnetcore-ThirdPartyNotices.txt`）；自包含的 `DeepSeekDesktop.Updater.exe` 内嵌裁剪后的 .NET 运行时，适用相同许可。WPF 使用 Windows 系统组件。
- 产品交互参考：[lbjlaq/Antigravity-Manager](https://github.com/lbjlaq/Antigravity-Manager)。本项目未复制其源代码、图标或其他资源。
- 清言协议参考：[Lequait/dsh-glm-web](https://github.com/Lequait/dsh-glm-web)，commit `a774779de6d06017ec606b82dde1e51f26e4e3fe`，MIT。参考 `lib/chatglm.js` 中的 HTTP 端点、签名、请求体和事件流事实，在本项目独立实现 C# 适配，未捆绑或执行其 JavaScript。保留其版权与许可证如下。
- 清言本地 HTTP 服务使用 Microsoft ASP.NET Core/Kestrel，MIT；许可证见 `runtime/aspnetcore-LICENSE.txt`。
- CodeBuddy / WorkBuddy 协议参考 [iJetLi/deepseek-harness-codearts](https://gitee.com/iJetLi/deepseek-harness-codearts)，commit `6fa74723d42ff605d1de349589c21a1ac4eb7ba2`，MIT，Copyright (c) 2026 Jet。根据其认证、模型目录、积分查询与 Chat Completions 协议独立实现 C#，不捆绑或执行该项目的 TypeScript / Node 插件。该项目的 MIT 许可证与下方 dsh-glm-web MIT License 条款相同，版权声明为 `Copyright (c) 2026 Jet`。
- DeepAI Code 协议参考 [2951461586/DeepAICode2API](https://github.com/2951461586/DeepAICode2API)（commit `7cf36e0d57aa281d5ed81254bdc85f64677763ec`，MIT，Copyright (c) 2026 DeepAICode2API contributors）与 [REALOIYO/dsh-deepai-connector](https://github.com/REALOIYO/dsh-deepai-connector)（commit `6642f1e6fdc82e071ae80fab89f3c49fbb5b70e4`，MIT）。仅参考其公开的 HTTP 端点、请求头、PKCE 登录、机器指纹规则与错误语义独立实现 C#，未复制源码，不捆绑 Go/Node 运行时、号池、批量注册或官方专有 helper。相关 MIT 许可证条款与下方 dsh-glm-web MIT License 相同。
- Grok OAuth/Responses 协议事实参考 [Cherry Studio v2.1.6](https://github.com/CherryHQ/cherry-studio/tree/v2.1.6) 的 Grok 供应商、PKCE 和请求适配。上游采用 AGPL-3.0；本项目未复制或嵌入其 TypeScript 源码，按公开协议事实独立实现 C#。同时参考 [xAI OIDC 元数据](https://auth.x.ai/.well-known/openid-configuration) 与 [官方集成文档](https://docs.x.ai/build/cli/headless-scripting)。未捆绑 Grok CLI 或其认证文件，不代表获得 xAI 官方背书。
- 界面字体：[Chakra Petch](https://github.com/m4rc1e/Chakra-Petch)（Medium / SemiBold / Bold，取自 [google/fonts](https://github.com/google/fonts/tree/main/ofl/chakrapetch)）与 [JetBrains Mono](https://github.com/JetBrains/JetBrainsMono)（Regular / SemiBold），均为 SIL Open Font License 1.1。字体文件未修改，以 WPF 资源形式内嵌在 `DeepSeekDesktop.exe` 中，仓库副本与许可证位于 `src/DeepSeekDesktop/Assets/Fonts/`。许可证全文见下方。

校验信息见 `engine-lock.json`。发布包中的 `.exe` 尚未进行代码签名。

## dsh-glm-web MIT License

Copyright (c) 2026 Lequait

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.

## SIL Open Font License 1.1（Chakra Petch、JetBrains Mono）

Copyright 2018 The Chakra Petch Project Authors (https://github.com/m4rc1e/Chakra-Petch.git)

Copyright 2020 The JetBrains Mono Project Authors (https://github.com/JetBrains/JetBrainsMono)

This Font Software is licensed under the SIL Open Font License, Version 1.1.
This license is copied below, and is also available with a FAQ at:
https://openfontlicense.org

-----------------------------------------------------------
SIL OPEN FONT LICENSE Version 1.1 - 26 February 2007
-----------------------------------------------------------

PREAMBLE
The goals of the Open Font License (OFL) are to stimulate worldwide
development of collaborative font projects, to support the font creation
efforts of academic and linguistic communities, and to provide a free and
open framework in which fonts may be shared and improved in partnership
with others.

The OFL allows the licensed fonts to be used, studied, modified and
redistributed freely as long as they are not sold by themselves. The
fonts, including any derivative works, can be bundled, embedded, 
redistributed and/or sold with any software provided that any reserved
names are not used by derivative works. The fonts and derivatives,
however, cannot be released under any other type of license. The
requirement for fonts to remain under this license does not apply
to any document created using the fonts or their derivatives.

DEFINITIONS
"Font Software" refers to the set of files released by the Copyright
Holder(s) under this license and clearly marked as such. This may
include source files, build scripts and documentation.

"Reserved Font Name" refers to any names specified as such after the
copyright statement(s).

"Original Version" refers to the collection of Font Software components as
distributed by the Copyright Holder(s).

"Modified Version" refers to any derivative made by adding to, deleting,
or substituting -- in part or in whole -- any of the components of the
Original Version, by changing formats or by porting the Font Software to a
new environment.

"Author" refers to any designer, engineer, programmer, technical
writer or other person who contributed to the Font Software.

PERMISSION & CONDITIONS
Permission is hereby granted, free of charge, to any person obtaining
a copy of the Font Software, to use, study, copy, merge, embed, modify,
redistribute, and sell modified and unmodified copies of the Font
Software, subject to the following conditions:

1) Neither the Font Software nor any of its individual components,
in Original or Modified Versions, may be sold by itself.

2) Original or Modified Versions of the Font Software may be bundled,
redistributed and/or sold with any software, provided that each copy
contains the above copyright notice and this license. These can be
included either as stand-alone text files, human-readable headers or
in the appropriate machine-readable metadata fields within text or
binary files as long as those fields can be easily viewed by the user.

3) No Modified Version of the Font Software may use the Reserved Font
Name(s) unless explicit written permission is granted by the corresponding
Copyright Holder. This restriction only applies to the primary font name as
presented to the users.

4) The name(s) of the Copyright Holder(s) or the Author(s) of the Font
Software shall not be used to promote, endorse or advertise any
Modified Version, except to acknowledge the contribution(s) of the
Copyright Holder(s) and the Author(s) or with their explicit written
permission.

5) The Font Software, modified or unmodified, in part or in whole,
must be distributed entirely under this license, and must not be
distributed under any other license. The requirement for fonts to
remain under this license does not apply to any document created
using the Font Software.

TERMINATION
This license becomes null and void if any of the above conditions are
not met.

DISCLAIMER
THE FONT SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND,
EXPRESS OR IMPLIED, INCLUDING BUT NOT LIMITED TO ANY WARRANTIES OF
MERCHANTABILITY, FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT
OF COPYRIGHT, PATENT, TRADEMARK, OR OTHER RIGHT. IN NO EVENT SHALL THE
COPYRIGHT HOLDER BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER LIABILITY,
INCLUDING ANY GENERAL, SPECIAL, INDIRECT, INCIDENTAL, OR CONSEQUENTIAL
DAMAGES, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING
FROM, OUT OF THE USE OR INABILITY TO USE THE FONT SOFTWARE OR FROM
OTHER DEALINGS IN THE FONT SOFTWARE.
