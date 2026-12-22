# FinEdu 线上授权服务与交付边界

本文说明线上授权服务（Python 参考实现 `authority-py/`，C / MSVC 实现 `authority/`）、`backend/remote_authority.py` 受管适配器，以及如何把
[离线授权](offline-auth.md) 的交付边界补成可部署的受管方案。默认本机安装仍是未受管的本机演示模式。

## 1. 边界与结论

| 原边界 | 处理方式 |
| --- | --- |
| 真实远程 C 服务端的首次身份绑定、联网签发与撤销通知仍需联调 | 新增独立在线授权服务：一次性授权码绑定设备、设备凭证换取 Ed25519 签名许可证、服务端撤销并递增 epoch；桌面 `RemoteAuthority` 实现在线确认、撤销查询与后台轮询（默认 60 秒）。 |
| 默认安装仍允许普通本机登录，离线 Timer 不是强制联网许可证 | 发行版分成两类：未受管安装保持本机演示；受管发行版必须配置签名部署策略 + 固定信任锚，启动时缺失/损坏即拒绝启动（不降级本机模式），且未绑定设备/未通过在线确认的账户无法登录。 |
| 隔离只是应用内访问控制，不是操作系统级多用户文件隔离 | 明确三层模型（§6）：受管部署优先一人一个 Windows 账户/设备实现 OS 级隔离；同一 Windows 账户内提供应用层账户隔离 + DPAPI/口令派生加密；如实记录剩余风险与后续加密路线。 |

受管模式仍无法阻止拥有本机管理员权限的人改程序、抓内存或伪造本地检查；它把“离线 Timer 可以脱离服务端续期”的缺口收敛为：受管发行版必须能验证服务端签名、绑定设备并在联网时接受撤销。

## 2. 架构

```text
桌面端本地后端 (backend/api.py, 仅 127.0.0.1)
   │  登录时 OfflineGrants.confirm → RemoteAuthority.subject/confirm
   │  后台轮询 RemoteAuthority.check（撤销通知）
   ▼  HTTPS（回环调试允许 http://127.0.0.1）
authority-py/service.py  在线授权服务（Python / FastAPI 参考实现，经 authority_py 导入别名包加载）
authority/               在线授权服务（C / MSVC 独立构建入口，核心源码在 server-c/authority/；推荐生产构建）
   │  SQLite 云数据库（用户 / 设备 / 一次性授权码 / 撤销记录 / 审计）
   ▼
受管部署：TLS 终端（反向代理 / 云负载均衡）+ 管理令牌保护的 /admin/*
```

另有**统一服务端** `server-c/` 把本授权服务与共享平台服务端整合到同一个进程和端口：授权路由不变，六条 `/sharing/v1/*` 路由使用 `Authorization: Bearer <accessToken>` 鉴权，拒绝以离线许可证访问；批处理 `Start-Server.bat --port 8989` 可直接启动，详见 [server-c/README.md](../server-c/README.md)。

两份实现共用同一 HTTP 契约（§4）、同一令牌格式与同一 SQLite 表结构，可以互换部署、读写同一个数据库
文件；`authority-py/` 是 Python 参考实现，`authority/` 是用 MSVC 构建的 C 实现入口（仅依赖 Windows 自带
Winsock/CNG 与运行时的 64 位 `sqlite3.dll`，见 [authority/README.md](../authority/README.md)）。

- **信任锚**：签发密钥是 32 字节 Ed25519 seed（`authority-py/ed25519.py` 纯标准库实现，RFC 8032 向量测试）。桌面端只信任受管部署策略里绑定的公钥；`FINEDU_MANAGED_TRUST_KEY` 必须在受管发行版中固定，策略文件单独被篡改或替换为他人密钥会被拒绝。
- **不传播本机凭据**：设备凭证是每设备随机 256 位密钥，注册时经 HTTPS 发送一次并以 SHA-256 哈希入库；桌面本地以 DPAPI（额外绑定本地账户用户名 + 盐指纹）封装。在线服务永远收不到本机口令、`X-FinEdu-Auth`、DPAPI 信封或模型密钥。

## 3. 云数据库（SQLite；`authority-py/service.py` 与 `server-c/authority/store.c` 共用同一结构）

| 表 | 内容 | 安全约束 |
| --- | --- | --- |
| `users` | `user_id`(随机 `usr_`+24 hex)、`login`（管理标签）、`role(teacher/student)`、`status(active/disabled)`、`org`（组织，缺省 `default`） | 角色仅服务端管理端设置；桌面端另校验“仅内置 `teacher` 映射教师角色”；`org` 决定共享空间（C 端自动迁移旧库） |
| `devices` | `device_id`(`dev_`+24 hex)、`user_id`、`secret_hash`、`label`、`status(active/revoked)`、`last_seen_at`、`revoke_reason` | 只存设备密钥 SHA-256；不存明文 |
| `enrollment_codes` | `code_hash`、`user_id`、`expires_at`、`used_at`、`used_device_id` | 只存 SHA-256；单次使用；默认 15 分钟，范围 60–86400 秒 |
| `revocations` | 单调 `epoch`、`target_type(device/user)`、`target_id`、`reason`、`created_at` | 每次有效撤销 epoch+1；重复撤销幂等不膨胀 |
| `audit` | 时间、事件、主体、短说明 | 不记录密钥、授权码原文或请求头 |
| `meta` | `revocation_epoch` | 许可证携带该 epoch |

C 实现（`server-c/authority/store.c`）创建与访问的是同样的表、约束与 WAL 模式，测试验证了两者双向读写同一数据库
文件（C 写 → Python `AuthorityStore` 读；Python 预配 → C 服务签发；同一授权码不能被两边重复消费）。

组织与共享空间：`org` 缺省为 `default`（映射到既有的 `local` 共享空间），其它组织映射为
`org-<id>`；统一服务端的共享列表/下载/上传/撤回都按调用者组织空间校验，跨组织返回 404，
游标也绑定空间。

生产化时把 `AuthorityStore` 的 SQL 迁移到托管 PostgreSQL/MySQL，并启用备份、最小权限账号与 TLS 强制；接口与签名格式不变。

## 4. 协议

| 方法与路径 | 鉴权 | 说明 |
| --- | --- | --- |
| `GET /health` | 无 | `{ok, issuer, kid, epoch}` |
| `POST /v1/enroll` | 一次性授权码 | body `{code, deviceSecret, label?}` → 201 `{binding, issuer, keyId, deviceId, userId, role}`；授权码错误/过期/已用统一 403 |
| `POST /v1/device/authorize` | `X-Device-Id` + `X-Device-Secret` | 设备/用户为 active → 200 `{license, accessToken, expiresAt, offlineExpiresAt, accessExpiresAt, epoch}`；凭证错误 401；已撤销/禁用 403 |
| `GET /v1/device/status` | 同上 | 凭证有效时 200 `{active, epoch, reason?}`；撤销设备返回 `active:false`，用于明确撤销通知而非网络歧义 |
| `POST /admin/users` | `X-Authority-Admin` | 创建 `{login, role, org?}` → 201 `{userId, login, role, org, status}`；重复 409；非法 org 422 |
| `GET /admin/users` | 同上 | 用户与设备列表（不含密钥） |
| `POST /admin/enrollments` | 同上 | `{userId, ttlSeconds?}` → 201 `{code, userId, expiresAt}` |
| `POST /admin/revoke` | 同上 | `{targetType, targetId, reason?}` → `{epoch}`；用户级撤销同时撤销其设备 |

令牌均为 `base64url(JSON 负载, 键排序、无空格) . base64url(Ed25519 签名)`，版本 `v=1`，`iss` 固定为签发方，`kid` 为公钥 SHA-256 前 8 字节 base64url。

- **binding**（`typ=finedu.binding`）：`sub`(用户)、`device`、`role`、`iat`、`jti`。桌面核对签名、`iss/kid`、角色与本地账户权限一致（仅 `teacher` 可为 `teacher`）、ID 正则，并把绑定文件指纹绑定到本地 `(username, salt)`。
- **license**（`typ=finedu.license`，离线许可证）：`sub`、`device`、`role`、`iat`、`nbf`、`exp`、`offlineUntil`、`epoch`、`jti`。`exp` 是短期在线窗口（默认 900 秒），`offlineUntil` 是独立的离线上限（教师、学生均为 30 天）。桌面在登录/联网确认时验证签名与全部绑定字段，只把 `offlineUntil` 作为离线授权上限交 `OfflineGrants`，后者再取角色本机上限的较早者；**离线许可证不得作为在线 API/共享接口凭据**。
- **access**（`typ=finedu.access`，在线访问令牌）：`sub`、`device`、`role`、`iat`、`nbf`、`exp`、`epoch`、`jti`，与许可证同次签发、同样短窗口（默认 900 秒，`--access-ttl` 可调）。共享平台等在线接口只接受该令牌；服务端每次请求实时查库复核设备/用户状态，撤销或禁用立即生效。断网期间离线许可证无法即时获知撤销，到期后必须重新联网换取新令牌。
- **deployment policy**（`typ=finedu.deployment`）：`issuer`、`kid`、`authorityUrl`、`publicKey`；`authorityUrl` 必须 `https://`（仅回环地址允许 `http://127.0.0.1` / `http://localhost` 调试）。

## 5. 受管部署（强制在线激活）

服务端启动（推荐 C / MSVC 构建；需要 MSVC x64 工具集与 64 位 `sqlite3.dll`，详见 `authority/README.md`）：

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File authority\build.ps1
.\authority\build\finedu_authority_c.exe keygen --out signing-key.json
$env:FINEDU_AUTHORITY_ADMIN_TOKEN = '<至少 16 位随机管理令牌>'
.\authority\build\finedu_authority_c.exe serve --db authority.sqlite3 --key signing-key.json --port 8787
# 生产：仅监听内网/回环，由带有效证书的反向代理对外提供 https://auth.example.edu
```

Python 参考实现（同协议、同数据库结构，便于对照或在本机没有 MSVC 时使用）：

```powershell
python -m authority-py keygen --out signing-key.json
$env:FINEDU_AUTHORITY_ADMIN_TOKEN = '<至少 16 位随机管理令牌>'
python -m authority-py serve --db authority.sqlite3 --key signing-key.json --port 8787
```

管理端预配（管理令牌只放请求头，勿写入脚本或日志）：

```powershell
curl -X POST https://auth.example.edu/admin/users -H "X-Authority-Admin: $env:ADMIN" `
     -H 'Content-Type: application/json' -d '{"login":"2026-08-001","role":"student"}'
curl -X POST https://auth.example.edu/admin/enrollments -H "X-Authority-Admin: $env:ADMIN" `
     -H 'Content-Type: application/json' -d '{"userId":"usr_...","ttlSeconds":900}'
# 撤销（支持 device / user）
curl -X POST https://auth.example.edu/admin/revoke -H "X-Authority-Admin: $env:ADMIN" `
     -H 'Content-Type: application/json' -d '{"targetType":"device","targetId":"dev_...","reason":"lost"}'
```

受管桌面发行版：仅授权模式沿用旧策略；需要同时启用在线共享的部署请使用[整合服务端试用清单](unified-pilot.md)，由签发机生成 `sharing: "unified-v1"` 的签名策略。

1. 预置专用账户库（`account.sqlite3`），不依赖内置 demo 口令；后端在受管模式下发现账户库不存在会拒绝启动，也不会在登录时用 demo 默认口令兜底（未绑定设备/未在线确认的账户一律 401/403）。
2. 配置 `FINEDU_MANAGED_POLICY=<签名部署策略文件路径>` 与 `FINEDU_MANAGED_TRUST_KEY=<签发公钥 base64url>`；发行版启动器应固化这两个值并设置 `FINEDU_REQUIRE_MANAGED=1` 防止缺失策略时静默降级。`backend/__main__.py` 在启动时校验：缺策略/缺信任锚/策略验签失败/账户库不存在 → 打印 `error:` 并以退出码 2 退出，不提供本机登录。
3. 首次绑定（运维在用户机上执行一次，需要本地账户已存在）：

```powershell
python -m backend.remote_authority enroll --username student --label lab-pc-01  # 按提示输入一次性授权码
python -m backend.remote_authority forget --username student   # 仅删除本机绑定文件，不退还授权码
```

之后桌面登录：`mode=local` 与 `mode=enable` 都必须通过 `RemoteAuthority.confirm` 的在线确认（`enable` 同时落盘离线授权）；`mode=offline` 使用已有离线授权与设备绑定，验证失败不删除学习数据。服务不可用返回 503 且保留原授权，设备被撤销/账户被禁用返回 403 并作废对应授权与会话。

## 6. 撤销语义与隔离边界

**撤销通知**：在线登录/续期每次都实时调用 `/v1/device/authorize`；已登录的在线会话与离线会话由后端后台任务每 60 秒调用适配器 `check(subject)`（`AUTHORITY_POLL_SECONDS`，测试可调小），发现撤销后撤销本机离线授权、离线令牌、在线令牌与会话上下文。断网期间无法实时收到撤销：这是离线授权的固有权衡，建议用较短的离线上限或缩短轮询间隔控制暴露窗口，到期后必须重新在线确认。

**隔离（回应“应用内访问控制 ≠ OS 级多用户隔离”）**：

1. **OS 账户级（推荐用于学校/机构受管部署）**：一台设备只给一个学生使用，或 Windows 多用户一人一个系统账户/受管配置文件；Windows ACL 天然隔离 `%LOCALAPPDATA%`，本应用不再承担跨用户保密。受管部署文档要求按此配置，设备绑定也天然对应“一设备一用户”。
2. **应用账户级（当前已实现）**：同一 Windows 用户下的多账户由应用 ACL 隔离：注册账户使用 `profiles/<sha256(salt)[:32]>/` 独立目录；口令/凭据/离线授权/设备密钥均经 DPAPI + 账户材料派生熵封装；离线令牌只读本人数据。它不是 OS 级隔离：同一 Windows 用户下另一个本地账户若直接读文件系统，仍可看到明文的共享资源与学习档案文件。
3. **补齐路线（同一 Windows 账户共享场景）**：为每个账户引入随机内容密钥（DPAPI + 口令派生 KEK 封装），对 `workspaces/**`、`study-coach/**`、`sharing/**`、`deliveries/**` 静态加密后再落盘；导出时按用户显式动作解密；登出/锁定清空内存密钥；目录 ACL 收紧到当前用户、SYSTEM、Administrators。该改动涉及现有明文文件格式迁移，列为后续工作，不在本次范围内；在此之前必须如实告知用户第 2 条的剩余风险，不得宣称已实现 OS 级隔离。

## 7. 环境变量

| 变量 | 作用 |
| --- | --- |
| `FINEDU_MANAGED_POLICY` | 签名部署策略文件路径（受管模式下必需） |
| `FINEDU_MANAGED_TRUST_KEY` | 受管模式固定信任锚（签发公钥 base64url，必需） |
| `FINEDU_REQUIRE_MANAGED=1` | 缺少策略时拒绝启动，防止受管发行版静默降级为本机模式 |
| `FINEDU_AUTHORITY_TIMEOUT` | 适配器 HTTP 超时秒数（默认 8，限制 1–30） |
| `FINEDU_AUTHORITY_ADMIN_TOKEN` | 仅服务端进程（C 的 `serve` / `python -m authority-py serve`）读取，≥16 字符，不接受命令行传入 |
| `FINEDU_AUTHORITY_DB` | C 版 `serve` 未传 `--db` 时的数据库路径回退（`--db` 优先） |
| `SQLITE3_DLL` | 覆盖构建脚本选用与运行时加载的 64 位 `sqlite3.dll` 路径（缺省用 exe 同目录或 Python 安装目录中的 x64 DLL） |
| `MSVC_DIR` / `WINSDK_VERSION` | 可选：覆盖 `authority/build.ps1` 自动定位到的 MSVC 工具集目录（含 `bin\Hostx64\x64\cl.exe`）/ Windows SDK 版本 |

## 8. 验证

```powershell
.\.venv\Scripts\python.exe -m unittest tests.test_online_authority tests.test_offline tests.test_auth -v
# C / MSVC 实现（缺少 exe 时会调用 authority\build.ps1 自动构建）
.\.venv\Scripts\python.exe -m unittest tests.test_online_authority_c -v
```

C 实现对应测试 `tests/test_online_authority_c.py`（19 项）：真实子进程 + 回环 HTTP 覆盖 CLI 护栏与
`keygen`/`selftest`、一次性授权码与哈希落库、管理端鉴权与输入校验（含畸形/重复键/超大请求体）、
设备签发（Python `verify_license` 独立校验 C 签名令牌）、撤销 epoch 与设备状态、并发请求、`RemoteAuthority`
联调（绑定/确认/撤销/受管登录轮询失效）以及 C 与 Python 两种实现在同一数据库上的双向互通。

`tests/test_online_authority.py` 覆盖：Ed25519 RFC 8032 向量；许可证/绑定/策略令牌篡改、受众/设备/角色/时间窗口校验；一次性授权码与会话哈希落库（数据库文件不含授权码、设备密钥、管理令牌明文）；管理端鉴权与输入校验；设备签发与撤销（设备级/用户级、epoch 单调、幂等）；真实 loopback 服务上的桌面适配器绑定/确认/撤销/服务不可用；受管策略加载与信任锚缺失/错误时 fail-closed；`backend/__main__.py` 受管启动拒绝无策略/无预配账户库；`create_app` 受管登录强制在线授权及后台轮询撤销后会话失效。测试不联网、不使用真实密钥。
