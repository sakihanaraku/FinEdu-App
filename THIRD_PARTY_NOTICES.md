# 第三方声明

FinEdu 使用以下第三方作品。感谢原作者的开源分享。

应用内「设置 → 关于 FinEdu」页在「第三方许可」卡片中列出上述声明，并展示 FinEdu 本程序（MIT）与 Markdig、WpfMath / XamlMath.Shared、llama.cpp、.NET 8 / WPF 的许可证全文；正文存放于 `desktop\Licenses.cs`，更新许可或版本时须与本文档、`LICENSE` 及上游原文同步。

思考档位滑块为项目自有 WPF 自绘设计，仅风格参考 Codex，不参考或移植其他开源项目，不包含外部代码、图片或素材。

## Markdig

- 项目：<https://github.com/xoofx/markdig>
- 版本：`1.6.0`（NuGet 包引用，见 `desktop\FinEduApp.csproj`）
- 许可：BSD-2-Clause License
- 使用范围：在 `desktop\MarkdownRenderer.cs` 中解析 CommonMark / GFM（表格、任务列表、删除线、自动链接）与数学公式扩展语法。

## WpfMath / XamlMath.Shared

- 项目：<https://github.com/ForNeVeR/wpf-math>
- 版本：`2.1.0`（NuGet 包引用，见 `desktop\FinEduApp.csproj`）
- 许可：MIT License；其内嵌的 Computer Modern 数学字体采用 Knuth License，`jlm_msam10.ttf` 采用 SIL Open Font License 1.1（OFL-1.1）
- 使用范围：在 `desktop\LatexRenderer.cs` 中离线将 LaTeX 数学公式渲染为 WPF 矢量图形。

## llama.cpp

- 项目：<https://github.com/ggml-org/llama.cpp>
- 版本：上游标签 `b6500`（提交 `a7a98e0fffed794396b3fbad4dcdbbc184963645`）
- 许可：MIT License，Copyright (c) 2023-2024 The ggml authors
- 随仓源码：`server-c\third_party\llama.cpp\` 保存该版本用于构建本地离线推理 worker 的源码子集；上游 `LICENSE`、`AUTHORS` 与 `licenses\` 目录原样保留。本项目未修改该目录中的上游源码，也未在此仓库中分发完整的 llama.cpp 工具、示例或测试。
- 使用范围：`server-c\local-ai\main.c` 是 FinEdu 自研的本地离线问答 worker，自行负责进程协议、模型与引擎管理。它调用并静态链接上游 `llama` / `ggml` 库，在桌面端的独立本机进程中加载 GGUF 模型并生成文字；只经私有 stdin/stdout 管道与后端通信，不监听网络端口，也不链接进远端 `finedu_server_c.exe`。worker 的构建入口是 `server-c\build-local.ps1`。
- 分发边界：本仓库不包含模型权重、已编译的 worker 或 CUDA 缓存。模型权重适用其发布者另行声明的许可；可选 Vulkan/CUDA 引擎运行资产按其来源及相关组件的许可与声明分发。已编译的桌面端 worker 旁随附 `LICENSE-llama.cpp.txt`（上游 MIT 许可全文）。构建与携带清单见 [本地问答说明](docs/offline-auth.md#本地问答)。
