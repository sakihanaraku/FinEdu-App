# 第三方声明

FinEdu 使用或参考了以下第三方作品。感谢原作者的开源分享。

## dsh-reasoning-effort

- 项目：<https://github.com/HanaAyane/dsh-reasoning-effort>
- 作者：HanaAyane
- 许可：MIT License（版权声明与许可全文见本文件末尾）
- 使用范围：
  - `desktop\EffortSlider.cs` 的滑条视觉与交互参考该项目 `src/client/index.tsx`、`runner-trail.ts`、`track-themes.ts`、`styles.ts` 的浅色主题实现，用 C#/WPF 重写：Gemini 浅色渐变轨道、像素辐射波纹、脉冲粒子、光晕、拖拽尾迹、白色圆形旋钮，以及拖动/吸附/键盘交互。
  - 本项目未再分发原项目的角色精灵图片（`assets/runners/*.png`）或其他图片素材；滑块中不含角色动画与模型家族切换。
- 修改说明：仅移植浅色主题中 Gemini 配色与滑块视觉/交互，固定使用 Gemini 主题与白色圆形旋钮（样式参考 `.re-effort-knob`）；未包含原项目的设置页、深色主题、角色精灵、模型家族切换、模型目录/模型切换逻辑。原项目基于 Canvas 2D 的部分混合效果（如 `mix-blend-mode: screen`）在 WPF 中以普通 alpha 叠加近似；像素辐射在 WPF 中以 4 DIP 网格位图近似。
- 原作者未对本项目作出任何担保；MIT 许可全文如下：

```text
MIT License

Copyright (c) 2026 HanaAyane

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
```

## Markdig

- 项目：<https://github.com/xoofx/markdig>
- 版本：`1.6.0`（NuGet 包引用，见 `desktop\FinEduApp.csproj`）
- 许可：BSD-2-Clause License
- 使用范围：在 `desktop\MarkdownRenderer.cs` 中解析 CommonMark / GFM（表格、任务列表、删除线、自动链接）与数学公式扩展语法。

## WpfMath / XamlMath.Shared

- 项目：<https://github.com/ForNeVeR/wpf-math>
- 版本：`2.1.0`（NuGet 包引用，见 `desktop\FinEduApp.csproj`）
- 许可：MIT License；其内嵌的 Computer Modern 数学字体采用 SIL Open Font License 1.1（OFL-1.1）
- 使用范围：在 `desktop\LatexRenderer.cs` 中离线将 LaTeX 数学公式渲染为 WPF 矢量图形。
