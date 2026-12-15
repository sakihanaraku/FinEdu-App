# FinEdu · AI 教育工作台

Windows 桌面应用，WPF / .NET 8 + Python 3.11 以上版本的 FastAPI。本版提供知识答疑、备课设计、练习生成、作业点评四种**独立的单次任务**，不会把上一个任务的内容自动发给下一个任务。

![FinEdu 界面预览](FinEdu-preview.png)

> 品牌名已改为 **FinEdu**。为兼容已有启动脚本、快捷方式和本地保存的密钥，可执行文件与命名空间仍为 `FinEduApp`，数据目录仍为 `%LOCALAPPDATA%\FinEduApp`。

> 多人/多 AI 协作、分工边界、接口契约与验证流程见 [HANDOVER.md](HANDOVER.md)。

## 运行

1. 在本工作区双击 `Start.cmd`。首次从纯源码搭建时，需要 Windows 10/11、Python 3.11+（建议 3.12，带 venv 与 pip）、.NET 8 SDK 和联网安装 Python 依赖的权限。已有编译产物时只需匹配的 .NET 8 Desktop Runtime 和本机有效的 Python 虚拟环境；脚本会校验 Python 版本与依赖，并在 `.venv` 缺失或损坏时重建。未全局安装 .NET SDK 时，可把 SDK 解压到 `.tools\sdk\`（`Start.cmd` 会自动优先使用它）。不要单独移动 exe，也不要将虚拟环境直接复制到别的机器。
2. 在左下角打开「密钥设置」，从 [DeepSeek 开放平台](https://platform.deepseek.com/) 获取自己的 Secret Key 后在密码框中输入，点击「应用密钥」。应用会用该密钥向 DeepSeek 读取模型目录；提交任务才发起生成，费用由该账户承担。
3. 选择任务类型后，在输入框右下方点击「模型与思考」胶囊打开浮层：可切换模型与思考等级（「关闭」或该模型支持的档位；思考等级用滑块调整，拖动时实时预览、松手提交，详见下节「思考等级滑块」），点「恢复默认」回到默认模型与默认等级；进入模型列表后可用右上角「刷新」重新获取目录。浮层支持点击外部、移动/缩放窗口或按 Esc 关闭；按 Esc 会先从模型/思考子视图返回主菜单。点击「填入示例」或自行输入，按 Ctrl+Enter 提交。可同时创建多个任务；左侧切换、查看，结果区可取消当前任务或复制结果。切换任务会载入对应的原始问题，请先保留未提交的修改。关闭应用会清空本次记录。
4. 若本地服务意外断开，进行中的任务会标记为失败并保留问题文本；点击左下角「密钥设置」即可重启本地服务并恢复界面后重试。仅本次使用的密钥需要重新输入；已勾选加密保存的密钥会自动恢复。

源码修改后请手动重建（启动脚本仅在缺失程序时构建）：

```powershell
python -m venv .venv  # 仅首次
.\.venv\Scripts\python.exe -m pip install -r backend\requirements.txt
.\.venv\Scripts\python.exe -m unittest discover -s tests -v
dotnet build desktop\FinEduApp.csproj -c Release
.\Start.cmd
```

`Start.cmd` 会自动优先使用 `.tools\sdk\dotnet.exe`；手工构建时也可将 `dotnet` 换为 `.\.tools\sdk\dotnet.exe`。测试使用虚构密钥和模拟 HTTP 接口，不调用付费 API。请不要以多个 Uvicorn worker 启动后端，调度器与会话状态属于单个子进程。

## 思考等级滑块

![思考等级滑块浮层](FinEdu-effort.png)

选择模型后，在「模型与思考」浮层点击「思考」进入思考等级滑块。可以点击轨道或拖动调整（拖动过程中档位标签与选中刻度实时跟随最近档位，松开后吸附到最近档位并提交）；也可以用键盘 `←`/`→`/`Home`/`End` 调整，`Esc` 先返回主菜单、再按 `Esc` 关闭浮层。轨道上的波纹、像素粒子、速度线、光晕与拖拽尾迹会随档位和拖动速度变化，角色精灵按模型家族（DeepSeek、OpenAI、Claude、Gemini、Grok、Kimi、GLM、Qwen、MiniMax）自动选择。无思考档位的模型「思考」行禁用；「关闭」档不发送 `reasoning_effort`。

滑块视觉与角色精灵参考开源项目 [dsh-reasoning-effort](https://github.com/HanaAyane/dsh-reasoning-effort)（MIT）的浅色主题实现，用 WPF 重写；许可与修改说明见 [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md)。

## 程序元数据

根目录的 `app-meta.json` 是程序元数据的唯一来源，前端在启动时读取，修改后重启应用即可生效（无需重新编译）：

```json
{
  "name": "FinEdu",
  "version": "0.2.0",
  "codename": "alpha",
  "description": "AI 教育工作台"
}
```

- `name`、`description` 显示在侧栏品牌区与窗口标题；`version` 显示在窗口标题与版本胶囊的悬停提示中；`codename` 显示为侧栏品牌名右侧的胶囊形标签。
- 版本代号推荐 `alpha`（琥珀色）或 `beta`（薄荷绿）；其他 1–12 位字母、数字或连字符的代号会以中性色显示；留空、过长或含非法字符时不显示胶囊。`version` 建议使用 `主版本.次版本.修订号`（如 `0.2.0`）。`tests/test_metadata.py` 会校验当前元数据文件：名称与描述非空、版本号格式、代号属于受支持的 `alpha` / `beta`。
- 从仓库内运行（包括 `desktop\bin\Release\net8.0-windows\FinEduApp.exe`）时优先读取仓库根目录的 `app-meta.json`；独立分发时使用可执行文件旁的构建副本。缺失或内容损坏时回退到默认值（FinEdu、无版本胶囊），应用仍可正常启动。
- 程序集版本、标题与产品名在 `desktop\FinEduApp.csproj` 与 `desktop\app.manifest` 中单独维护（当前为 0.2.0），升级发行版本时请与 `app-meta.json` 保持一致。

## 密钥与数据边界

- 前端使用 PasswordBox / SecurePassword，不读回现有密钥，不写入配置、历史或日志。设置时只在本机短暂转换输入字节，使用 Windows DPAPI（CurrentUser）封装后传给后台，并在 `finally` 清理临时缓冲区。后端只返回配置状态，不提供密钥读取接口。
- 默认仅后端进程内存持有密钥；勾选记住后，后端使用 DPAPI 加密并原子写入 `%LOCALAPPDATA%\FinEduApp\key.dpapi`。取消勾选并应用新密钥，或点击「移除密钥」，会删除已保存的密钥。密钥变更会取消本实例未完成的任务。建议同一 Windows 用户只打开一个实例。移除本地密钥并不等于在平台撤销密钥。
- DPAPI 绑定 Windows 用户，并不能防止同一用户权限下的恶意程序或内存检查。实际调用时后端必须在内存中解密密钥。不要把密钥粘贴到问题框或提交含学生个人信息的内容。
- WPF 自动启动 Python 子进程，后端只监听 `127.0.0.1` 随机端口。独立的随机会话令牌通过进程标准输出交给父进程，不放入命令行。关闭窗口时先通过标准输入 EOF 通知退出，超时则强制结束子进程，避免遗留后台进程。禁用文档端点、访问日志、自动重定向和系统 HTTP 代理，不回传上游错误正文。
- 思考滑块使用的 9 套角色精灵图内嵌在程序集资源中（不联网加载），来源与 MIT 许可声明见 `THIRD_PARTY_NOTICES.md` 与 `desktop\Assets\Runners\LICENSE.txt`。
- 后端先经 HTTPS 调用 `https://api.deepseek.com/models` 读取模型目录，再调用 `https://api.deepseek.com/chat/completions`。FinEdu 不设额外的单次输出 token 上限：如果目录提供模型的 `max_output_tokens`，直接用作 `max_tokens`；否则省略该参数，由服务端使用默认值。远端的输出和上下文限制仍然有效。达到上限时提示截断，不会自动续写。网络需能直连该域名。

## 调度

- WPF 用异步 HTTP 与取消令牌，每个任务约 750 ms 查询一次。后台任务不会直接操作 UI；不同任务以 ID 关联，切换页面不会覆盖其他任务的结果。
- 后端最多并行生成 3 个任务，另允许 12 个等待任务；超额返回 429。生成最长等待 30 分钟（不含排队），模型目录单次请求最长等待 9 秒。取消可释放本地并发位，但已发出的请求仍可能在上游产生费用；不自动重试计费请求。
- 阻塞的 Windows 加解密与文件操作在专用单线程执行器串行处理，不阻塞事件循环。另有父进程退出监听线程。内存任务记录定期清理，后端保留约 30 分钟、至多 100 条已结束结果；前端本次会话最多显示 100 条。首版不包含持久会话库、文件解析或自主工具执行。
