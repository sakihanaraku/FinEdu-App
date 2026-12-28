# Windows 体验包启动器

本目录提供打包用的启动脚本模板。运行源码请使用仓库根目录的 [Start.cmd](../../Start.cmd)，具体环境见[快速开始](../../README.md#快速开始)。

两个脚本应与 FinEduApp.exe、backend、.venv 和 app-meta.json 放在同一个 FinEduRound2-Fix 目录中。仓库不包含编译好的程序、用户资料或 Python 运行环境。

| 启动脚本 | 使用的数据目录 |
| --- | --- |
| [独立启动](Start-FinEduRound2-Fix.cmd) | 当前 Fix 目录下的 .runtime/localappdata |
| [沿用原资料](Start-FinEduRound2-Fix-Existing.cmd) | 同级 FinEduRound2-Final 目录下已有的 .runtime/localappdata |

沿用原资料时，两个版本读写同一份数据。请保留原目录，切换版本前退出所有窗口和托盘实例。启动脚本检测到已有实例或找不到原资料时会停止。该检查不能防止直接双击程序造成同时运行。

启动器测试脚本使用组装好的 dist/FinEduRound2-Fix。运行测试前请先退出所有 FinEdu 实例。
