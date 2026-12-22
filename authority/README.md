# FinEdu 线上授权服务（C / MSVC 版）

`authority/` 是在线授权服务的 C 语言独立构建入口，使用 **MSVC（`cl.exe` x64）** 构建，仅依赖
Windows 自带库（Winsock、CNG/BCrypt）与运行时的 `sqlite3.dll`。它与 Python 参考实现
`authority_py/service.py` **协议一致、数据库结构一致**：两者生成同样的 HTTP 响应与 Ed25519 签名令牌，
可以读取同一个 SQLite 文件（可互换部署，测试中双向验证）。

- 默认只监听 `127.0.0.1`；面向远程部署时在前面放 TLS 反向代理（Nginx / 云负载均衡）。
- 管理令牌只从环境变量 `FINEDU_AUTHORITY_ADMIN_TOKEN`（≥ 16 字符）读取，不接受命令行参数。
- 数据库只存一次性授权码、设备密钥的 SHA-256 哈希，不存明文；不记录密钥、授权码原文或请求头。
- 签发密钥是 32 字节 Ed25519 seed；`keygen` 写入的密钥文件不覆盖已有文件。

## 目录结构

本目录提供独立入口与构建脚本；C 核心源码位于 `server-c/authority/`，由本脚本与整合服务端共用。

| 文件 | 作用 |
| --- | --- |
| `build.ps1` | 构建脚本：自动定位 MSVC 工具集与 Windows SDK，编译静态 CRT 无关的 Release 可执行文件，并复制 64 位 `sqlite3.dll` |
| `main.c` | 命令行入口：`keygen` / `serve` / `selftest`，密钥文件加载与校验，启动护栏 |
| `server-c/authority/ed25519.c/.h` | 自包含 Ed25519（RFC 8032，TweetNaCl 风格 16×16-bit limb 域运算，SHA-512 由 CNG 提供） |
| `server-c/authority/tokens.c/.h` | 规范化签名令牌（binding / license），键排序、无空格 JSON，与 `authority_py/tokens.py` 逐字节一致 |
| `server-c/authority/util.c`（含 `crypto`） | 基于 Windows CNG 的 SHA-256 / SHA-512 分片哈希、`BCryptGenRandom` 随机数、base64url |
| `server-c/authority/json.c/.h` | 严格 JSON 解析（拒绝重复键、非法转义、尾随数据、孤立代理项；区分整数与浮点） |
| `server-c/authority/store.c/.h` | 动态加载 `sqlite3.dll`，`AuthorityStore` 的 SQL 与事务（与 `authority_py/service.py` 相同的表结构） |
| `server-c/authority/server.c/.h` | Winsock HTTP/1.1 服务：每连接一线程、路由分发、管理端/设备鉴权、响应构造与优雅关闭 |
| `server-c/authority/util.c/.h` | 缓冲区、UTF-8 码点计数、常量时间比较、hex、base64url、宽字符转换 |
| `build/` | 构建产物（`finedu_authority_c.exe`、`sqlite3.dll`、`obj/`），不提交 |

## 构建（MSVC）

前置条件：

1. 已安装 MSVC x64 工具集（Visual Studio 2019/2022/2026 的 C++ 工作负载或 Build Tools 均可）；
2. 一个 64 位 `sqlite3.dll`（默认从 `%LOCALAPPDATA%\Programs\Python\Python3*\DLLs\sqlite3.dll`
   中挑选首个 **PE 机器类型为 x64** 的文件，可用 `SQLITE3_DLL` 覆盖）。

在仓库根目录执行：

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File authority\build.ps1
```

脚本行为：

- 直接在磁盘上定位 `VC\Tools\MSVC\<版本>\bin\Hostx64\x64\cl.exe` 与 `Windows Kits\10` 中同时具备
  UCRT 头文件和 x64 库的 SDK 版本（不调用 `vswhere` / `vcvars64.bat` / `reg.exe`，受限终端也可构建；
  可用 `MSVC_DIR`、`WINSDK_VERSION` 覆盖）；
- 构建时清空继承的 `INCLUDE`/`LIB`/`LIBPATH`/`CL` 并剔除 `PATH` 中的 Open Watcom 等第三方工具链目录，
  避免头文件/库混用；
- 编译参数：`/nologo /c /O2 /W3 /std:c11 /utf-8 /D_CRT_SECURE_NO_WARNINGS /GS /guard:cf`；
  链接参数：`/SUBSYSTEM:CONSOLE /GUARD:CF /DYNAMICBASE /NXCOMPAT bcrypt.lib ws2_32.lib shell32.lib`；
- 输出 `authority/build/finedu_authority_c.exe`，并把选中的 64 位 `sqlite3.dll` 复制到同目录。

> 源码不含中文（纯 ASCII），控制台输出为英文；HTTP 响应体仍按契约返回英文 `detail`。

## 运行

```powershell
# 1) 生成签发密钥（拒绝覆盖已有文件；stdout 只输出 publicKey / keyId）
.\authority\build\finedu_authority_c.exe keygen --out .\signing-key.json

# 2) 启动服务（管理令牌只放环境变量）
$env:FINEDU_AUTHORITY_ADMIN_TOKEN = '<至少 16 位随机管理令牌>'
.\authority\build\finedu_authority_c.exe serve `
  --db .\authority.sqlite3 --key .\signing-key.json --port 8787
```

命令行参数（也支持 `--flag=value`；`--db` 缺省时回退 `FINEDU_AUTHORITY_DB`）：

| 参数 | 说明 | 默认值 |
| --- | --- | --- |
| `--db PATH` | SQLite 数据库路径（父目录不存在会自动创建） | 环境变量 `FINEDU_AUTHORITY_DB`，否则必填 |
| `--key PATH` | `keygen` 生成的密钥文件（校验 `seed` 与 `publicKey` 一致） | 必填 |
| `--host ADDR` | 绑定地址（IPv4 字面量，`localhost` 视同 `127.0.0.1`） | `127.0.0.1` |
| `--port N` | 监听端口（1–65535） | `8787` |
| `--issuer NAME` | 签发方标识（1–64 个可打印字符），写入所有令牌的 `iss` | `finedu-authority` |
| `--proxy-headers` | 为兼容 Python 版 CLI 而接受，当前忽略 | 关闭 |
| `--help` / `-h` | 打印用法并退出 0 | — |

启动护栏（失败时 `stderr` 以 `error: ` 开头且退出码为 2）：缺少 `--db`/`--key`、管理令牌缺失或短于
16 字符、端口非法、未知参数、issuer 非法、密钥文件缺失/损坏/公私钥不匹配、`sqlite3.dll` 无法加载或
初始化失败、数据库无法打开、绑定失败（端口占用等）。

启动横幅：

```text
FinEdu authority service (C build, MSVC)
  base URL      : http://127.0.0.1:8787
  issuer        : finedu-authority
  key id        : <kid>
  press Ctrl+C to stop
```

`selftest` 运行 RFC 8032 测试向量（公钥派生、签名、验签）并输出 `selftest ok`。

## HTTP 契约

与 `docs/online-authority.md` §4 及 `authority_py/service.py` 完全一致（全部响应带
`Cache-Control: no-store`、`Content-Type: application/json` 与 `Connection: close`）：

| 方法与路径 | 鉴权 | 说明 |
| --- | --- | --- |
| `GET /health` | 无 | `{ok, issuer, kid, epoch}` |
| `POST /admin/users` | `X-Authority-Admin` | `{login, role}` → 201；重复 409；校验失败 422 |
| `GET /admin/users` | 同上 | 用户与设备列表（不含密钥哈希）与 `epoch` |
| `POST /admin/enrollments` | 同上 | `{userId, ttlSeconds?}` → 201 `{code, userId, expiresAt}`；未知用户 404；ttl 60–86400 |
| `POST /admin/revoke` | 同上 | `{targetType, targetId, reason?}` → `{epoch}`；未知目标 404 |
| `POST /v1/enroll` | 一次性授权码 | `{code, deviceSecret, label?}` → 201 `{binding, issuer, keyId, deviceId, userId, role}` |
| `POST /v1/device/authorize` | `X-Device-Id` + `X-Device-Secret` | 200 `{license, expiresAt, epoch}`；凭证错 401；已撤销 403 |
| `GET /v1/device/status` | 同上 | 200 `{active, epoch, reason?}`（吊销后仍返回 200 且 `active:false`） |

请求体限制：`Content-Length` 必须是 1–6 位十进制且 ≤ 16384；`Transfer-Encoding`、非对象 JSON、
重复键、多余字段、缺失必填字段一律 400；未知路径 `404 {"detail":"Not Found"}`。角色 TTL 默认教师
7 天、学生 30 天；`exp = offlineUntil = now + ttl`，`iat = nbf = now`，`epoch` 为当前撤销纪元。

令牌格式：`base64url(JSON 负载, 键排序、无空格) . base64url(Ed25519 签名)`，`v=1`；`kid` 为公钥
SHA-256 前 8 字节的 base64url。`binding` 负载键序 `device, iat, iss, jti, kid, role, sub, typ, v`；
`license` 键序 `device, epoch, exp, iat, iss, jti, kid, nbf, offlineUntil, role, sub, typ, v`。

## 实现要点

- **SQLite 初始化**：加载 `sqlite3.dll` 后显式调用一次 `sqlite3_initialize()`。CPython 自带的
  `sqlite3.dll` 以 `SQLITE_OMIT_AUTOINIT` 编译，若依赖 `sqlite3_open_v2()` 自动初始化会在其内部
  调用空函数指针崩溃；显式初始化后与 Anaconda / 官方 sqlite 构建行为一致。
- **并发**：`accept` 后每连接一个线程；所有数据库访问由一个 `CRITICAL_SECTION` 串行化，
  SQLite 连接以 `SQLITE_OPEN_FULLMUTEX` 打开并启用 `busy_timeout`、`journal_mode=WAL`、
  `foreign_keys=ON`；写操作用 `BEGIN IMMEDIATE` / `COMMIT`，失败回滚。
- **连接关闭**：响应后 `shutdown(SD_SEND)` 并短暂排空对端数据再关闭，避免“请求体超限直接 400”时
  客户端尚未发送完 body 导致 TCP RST 吞掉响应。
- **Ed25519**：基于 TweetNaCl 风格的 16×16-bit limb 有符号 64 位实现（MSVC 无 `__int128`）；
  曲线常量（`d`、`i`、基点）在启动时由域运算推导；`selftest` 与 `tests/test_online_authority_c.py`
  用 RFC 8032 向量及 Python 独立实现双向校验。
- **安全**：管理令牌与设备密钥哈希使用常量时间比较；不把管理令牌、授权码、设备密钥明文写入数据库
  或日志；`keygen` 以 `CREATE_NEW` 创建密钥文件。

## 测试

```powershell
.\.venv\Scripts\python.exe -m unittest tests.test_online_authority_c -v
```

测试文件 `tests/test_online_authority_c.py`（19 项，全部真实子进程 + 回环 HTTP）：

- CLI：`selftest`、`--help`、`keygen` 产物与 Python 实现的公钥/`keyId` 一致性、拒绝覆盖、缺参数/坏密钥/
  坏 issuer/缺管理令牌等护栏、启动横幅与 `Cache-Control: no-store`；
- 协议：一次性授权码单次使用与前缀 403、数据库文件不含授权码/设备密钥/管理令牌明文、管理端令牌校验与
  输入边界（400/404/409/422）、畸形 JSON/重复键/超大请求体、设备签发许可证（Python `verify_license`
  校验 `sub/device/role/exp/offlineUntil/epoch`）、教师/学生 TTL、设备级与用户级撤销、epoch 单调且
  幂等、设备状态 `active:false` 与 `reason`、24 个并发请求；
- 桌面适配器联调：`RemoteAuthority` 的 `enroll` / `subject` / `confirm` / `check`，角色不匹配拒绝，
  撤销后 `check` 返回 False 且 `confirm` 被拒，`create_app` 受管登录强制在线确认及后台轮询撤销后会话
  失效；
- 数据库互通：C 写库 Python `AuthorityStore` 可读；Python 预配的库可直接由 C 服务提供授权；同一授权码
  不能被两种实现重复消费。

## 已知差异与限制

- **仅 Windows x64**：依赖 Winsock、CNG/BCrypt、MSVC。不含 TLS，远程部署必须放在 TLS 反代之后。
- **绑定地址**：`--host` 只接受 IPv4 字面量与 `localhost`（未实现 IPv6 与主机名解析）。
- **HTTP/1.1**：每连接只处理一个请求并返回 `Connection: close`，不支持 keep-alive、分块传输或
  `Expect: 100-continue`（`Transfer-Encoding` 直接 400，与 Python 版行为一致）。
- **时间**：使用系统时钟（`time(NULL)`），不支持测试注入时钟；因此 C 版测试用“当前时间 ± 窗口”断言
  有效期，过期逻辑由 `tests/test_online_authority.py` 的 Python 时钟用例覆盖。
- **`--proxy-headers`**：仅为 CLI 兼容而接受，不读取 `X-Forwarded-*`。
- **JSON 解析比 Python `json` 严格**：拒绝重复键、孤立代理项与非整数数值的整数字段（Python 中后者
  为 422，行为等价）。
- **令牌字段顺序**：按固定键序手工构造，与 Python `json.dumps(sort_keys=True, separators=(',', ':'))`
  对 ASCII 负载的输出逐字节一致；`issuer` 含非 ASCII 字符时也按 UTF-8 原样写入（与
  `ensure_ascii=False` 一致）。
