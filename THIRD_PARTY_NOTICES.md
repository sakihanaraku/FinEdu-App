# 第三方声明

FinEdu 使用或参考了以下第三方作品。感谢原作者的开源分享。

## dsh-reasoning-effort

- 项目：<https://github.com/HanaAyane/dsh-reasoning-effort>
- 作者：HanaAyane
- 许可：MIT License（版权声明与许可全文见 `desktop\Assets\Runners\LICENSE.txt`）
- 使用范围：
  - `desktop\Assets\Runners\*.png`（9 个模型家族角色精灵图）直接取自该项目的 `assets/runners/`，保留了 `deepseek` / `openai` / `claude` / `gemini` / `grok` / `kimi` / `glm` / `qwen` / `minimax` 九个角色的浅色滑块配色与 16 帧跑动效果。
  - `desktop\RunnerThemes.cs`、`desktop\EffortSlider.cs` 中的轨道波纹、像素粒子、速度线、拖拽尾迹、角色跑动与拖动/吸附/键盘交互，参考该项目 `src/client/index.tsx`、`runner-trail.ts`、`track-themes.ts`、`runners.ts`、`styles.ts` 的浅色主题实现，用 C#/WPF 重写。
- 修改说明：仅移植浅色主题的滑块视觉与交互；未包含原项目的设置页、深色主题、冬装雪晶角色、模型目录/模型切换逻辑。原项目基于 Canvas 2D 的部分混合效果（如 `mix-blend-mode: screen`）在 WPF 中以普通 alpha 叠加近似。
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
