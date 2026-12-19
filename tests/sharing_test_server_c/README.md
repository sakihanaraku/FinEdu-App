# FinEdu 共享平台 v1 本地测试服务端（C 语言版）

这是 `tests/sharing_test_server.py` 的 C 语言重写版本，仅供本地测试/联调使用。
它与 Python 版**并存**、共用同一份账户库与同样的磁盘存储布局（`backend/sharing.py`），
对外 HTTP 契约（状态码、JSON 字段、错误中文提示）保持完全一致。

- 只监听 `127.0.0.1`，不联网、不读取 `FINEDU_DEEPSEEK_KEY`。
- 账户数据库始终以**只读**方式打开（`SQLITE_OPEN_READONLY`），绝不会创建或修改它。
- 控制台输出（启动横幅、错误信息）统一为**纯英文 ASCII/UTF-8**；`stderr` 错误以
  `error: ` 开头并以非零退出码结束。HTTP 响应体仍保持契约规定的中文提示。
- 登录响应 `profile` 与正式后端一致：内置演示账户 `teacher` / `student` 返回
  `null`，其他已注册账户返回 `sha256(salt)[:32]` 的小写十六进制目录 ID。

## 目录结构

| 文件 | 作用 |
| --- | --- |
| `build.ps1` | 构建脚本（PowerShell 5.1 兼容，不使用 `&&` / `||`） |
| `server.c` | 入口、启动护栏、HTTP/1.1 解析、路由分发、中间件、启动横幅与 `error:` 输出 |
| `sharing.h` / `sharing.c` | `SharingService`：六条 `/sharing/v1` 路由的存储、校验、游标、清理逻辑 |
| `accounts.h` / `accounts.c` | 只读账户库读取、PBKDF2 校验、登录限流（60 秒 5 次）、内存 token |
| `json.h` / `json.c` | 严格 JSON 解析（拒绝重复键、`NaN`、孤立代理、尾随数据、重复键；整数支持 128 位）与 Python 兼容的 JSON 字符串转义 |
| `crypto.h` / `crypto.c` | Windows CNG：SHA-256、HMAC-SHA256、PBKDF2、随机数、DPAPI 解密、base64url |
| `util.h` / `util.c` | 字符串缓冲、UTF-8/UTF-16 校验与计数、文件名/扩展名/内容（文本、PDF、ZIP Office）校验、宽字符路径与原子写、递归清理等 |
| `build/` | 构建产物（`finedu_sharing_test_server_c.exe`、`sqlite3.dll`），不提交 |

## 构建

前置条件：

1. 64 位 MinGW-w64 `gcc` 在 `PATH` 中；
2. 一个 64 位 `sqlite3.dll`。默认使用
   `C:\Users\akanexxxx\AppData\Local\Programs\Python\Python314\DLLs\sqlite3.dll`，
   可用环境变量 `SQLITE3_DLL` 覆盖为其他路径（无 `sqlite3.h` 头文件，直接链接 DLL）。

在仓库根目录执行：

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File tests\sharing_test_server_c\build.ps1
```

脚本会：

- 以 `-O2 -std=c11 -Wall -Wextra -Wno-unused-parameter -finput-charset=UTF-8 -fexec-charset=UTF-8`
  编译 6 个 `.c` 文件，链接 `sqlite3.dll` 以及 `-lws2_32 -lbcrypt -lcrypt32 -lshell32`；
- 输出 `tests/sharing_test_server_c/build/finedu_sharing_test_server_c.exe`；
- 将 `sqlite3.dll` 复制到 `build/` 同目录（运行时需与 exe 放在一起）。

## 运行

```powershell
.\tests\sharing_test_server_c\build\finedu_sharing_test_server_c.exe `
  --port 8791 `
  --accounts .\path\to\account.sqlite3 `
  --root .\path\to\sandbox-root `
  --session my-session-token
```

命令行参数（与同名环境变量二选一，命令行优先）：

| 参数 | 环境变量 | 默认值 |
| --- | --- | --- |
| `--port N` | `FINEDU_TEST_SERVER_PORT` | `8791`（`0-65535`） |
| `--accounts PATH` | `FINEDU_TEST_SERVER_ACCOUNTS` | `%LOCALAPPDATA%\FinEduApp\account.sqlite3` |
| `--root PATH` | `FINEDU_TEST_SERVER_ROOT` | `%LOCALAPPDATA%\FinEduApp\sharing-test-server` |
| `--session TOKEN` | `FINEDU_TEST_SERVER_SESSION` | 未提供时随机生成 base64url token，并打印在横幅中 |

其他：

- `--help` / `-h` 打印英文用法并退出 0；支持 `--flag=value` 与 `--flag value` 两种写法。
- PATH 支持 `~` 展开；相对路径会转换为绝对路径。
- 启动横幅（英文 UTF-8）：

```text
FinEdu sharing test server (C build)
  base URL      : http://127.0.0.1:8791/sharing/v1
  bind address  : 127.0.0.1:8791
  session token : <token>
  account store : <path> (read-only)
  storage root  : <root>\sharing
  press Ctrl+C to stop
```

### 启动护栏（失败时 stderr 输出 `error: ...` 且退出码非零）

- 账户数据库不存在或为空路径（**不会自动创建**）；
- 存储目录等于或位于 `%LOCALAPPDATA%\FinEduApp\sharing` 之内（防止误删真实数据）；
- 端口非法（非 `0-65535` 十进制数字）、未知参数、缺少参数值；
- 端口被占用（含 Winsock `10048` / `10013` 等绑定失败）；
- 监听/初始化失败。

## HTTP 契约

中间件与 Python 版保持相同顺序：

1. 校验 `X-FinEdu-Session`（常量时间比较）且必须没有 `Origin` 请求头，否则
   `403 {"detail":"拒绝访问。"}`；
2. 对 `PUT`/`POST` 校验 `Content-Length`：必须是 1-6 位十进制、无
   `Transfer-Encoding`；`PUT` 与 `/auth/*` 的 `POST` 上限 4096 字节，其他
   `POST`（共享 JSON 与分片）上限 200000 字节，否则 `413 {"detail":"请求大小无效。"}`；
3. 除 `/auth/state`、`/auth/login` 外要求 `X-FinEdu-Auth` 为有效 bearer token，
   否则 `401 {"detail":"请先登录。"}`。

所有响应带 `Cache-Control: no-store` 与 `Connection: close`。

认证路由（与 Python 版及正式后端一致）：

- `GET /auth/state` → `{"initialized","authenticated","loadError","accounts"}`；
- `POST /auth/login?username=...`（请求体为 DPAPI 加密的 UTF-16LE 口令）→
  `{"token","username","profile"}`，其中 `profile` 规则见上；错误口令 `401`，
  60 秒内 5 次失败后 `429`，账户库异常 `503`；
- `DELETE /auth/logout` → `{"authenticated":false}`，同时清理该会话的待上传分片。

共享路由（六条，行为与 `backend/sharing.py` 逐字节兼容）：

- `POST /sharing/v1/uploads`、`POST /sharing/v1/uploads/{id}/parts/{n}`、
  `POST /sharing/v1/uploads/{id}/complete`；
- `GET /sharing/v1/resources`（`limit`/`cursor`/`q`/`kind`/`mine`）、
  `GET /sharing/v1/resources/{id}/content`、`DELETE /sharing/v1/resources/{id}`。

## 磁盘布局

共享存储位于 `<root>\sharing`：

```text
<root>/sharing/
  resources/
    res_<24 hex>.json   # 元数据，键序与 Python json.dumps(..., ensure_ascii=False, separators=(',', ':')) 字节一致
    res_<24 hex>.bin    # 原始文件内容
  tmp/
    up_<24 hex>/part-0, part-1, ...   # 分片上传临时目录
```

元数据键序固定为：
`v, id, space, owner, role, kind, title, description, fileName, size, sha256, createdNs, createdAt`。
写入采用先 `.bin` 后 `.json` 的原子发布，撤回采用先 `.json` 后 `.bin`；
启动时会清理孤立文件、损坏元数据、校验不通过的资源、非法临时目录与只读残留。
与 Python 版共享同一目录可双向读写（见互通测试）。

## 测试

测试文件：`tests/test_sharing_test_server_c.py`（继承 `tests/test_sharing_test_server.py`
的 4 个验收场景并在 C 可执行文件上运行，另有 11 个 C 专项/互通用例）。

```powershell
$env:TEMP = '<可写的临时目录>'; $env:TMP = $env:TEMP
.venv\Scripts\python.exe tests\test_sharing_test_server_c.py -v
```

- 若 `build\finedu_sharing_test_server_c.exe` 不存在，测试会先调用 `build.ps1` 自动构建；
- 覆盖：控制台英文 UTF-8 横幅、启动失败 `error:` 前缀/非零退出码/护栏、CLI 参数、
  `profile` 规则、登录失败限流、中间件顺序与请求体限制、上传校验与冲突恢复、
  配额（32 个待完成上传）、磁盘布局字节比对、启动清理、游标失效、重启持久化，
  以及 Python 与 C 服务端在同一存储目录上的双向互通。

## 与 Python 版的已知差异 / 限制

- **HTTP/1.1 keep-alive**：C 版每个连接只处理一个请求并返回 `Connection: close`；
  Python（uvicorn）支持 keep-alive。客户端无感知，单请求语义一致。
- **搜索的大小写折叠**：C 版使用 `LCMapStringEx` 不变区域小写近似 Python
  `str.casefold()`；`ß → ss` 等特殊 casefold 规则未实现。
- **Office 文档校验**：C 版只解析标准 ZIP 中心目录（拒绝 zip64 / 多卷 / 超过 4096 项 /
  解压总量超过 256 MiB 的包），与 Python 仅依赖 `infolist` 的语义一致，但不会读取本地文件头。
- **游标签名密钥**：游标格式（JSON + HMAC-SHA256 前 16 字节 + 无填充 base64url）与
  Python 版相同，但签名密钥仅保存在内存中且随机生成，服务重启后旧游标返回 `422`。
- **时间上限**：`createdNs` 的合法上限与 Python `datetime` 实测一致（3001-01-19 附近，
  `32536850399999999999` ns），排序用上限再减 1 秒。
- **并发**：每个连接一个线程；全局存储操作与账户操作有临界区保护，但未做高并发压测。
- **未实测项**：20 MiB 单文件上限的端到端上传、IPv6（仅绑定 IPv4 `127.0.0.1`）、
  非本地磁盘 / 网络路径上的存储根。
- **仅支持 Windows**：依赖 Winsock、CNG/DPAPI、`CompareStringOrdinal` 与宽字符文件 API。
