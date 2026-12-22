# FinEdu 受管桌面与整合 C 服务端：试用接入清单

适用范围：Windows 桌面端 → 本机 FastAPI → 同一个整合 C 服务的授权及共享接口。**默认不联网共享。** 只有受信任的签名策略包含 `sharing: "unified-v1"` 时，在线会话才使用远端共享。未配置策略及旧的仅授权策略继续使用本机共享。不要把独立授权服务或旧版共享测试服务作为整合服务配置。

## 1. 先在隔离环境复验

在项目根目录的 PowerShell 执行。使用测试临时账户、签名密钥和随机回环端口，无需正式账户或模型密钥。要求本机已安装项目依赖、.NET 8、MinGW-w64 和 64 位 SQLite DLL。构建前确认未在运行待替换的服务程序。

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\server-c\build.ps1
dotnet build .\desktop\FinEduApp.csproj -c Release --no-restore
dotnet build .\tests\SharingInterop\SharingInterop.csproj -c Release
$env:FINEDU_TEST_DESKTOP_BRIDGE = '1'
try {
    .\.venv\Scripts\python.exe -m unittest -v tests.test_sharing_unified
} finally {
    Remove-Item Env:FINEDU_TEST_DESKTOP_BRIDGE -ErrorAction SilentlyContinue
}
```

期望 5 项通过，没有跳过。未设置测试开关时只跳过 .NET 客户端用例。该用例复用桌面 `Backend.cs` 和 `SharingApi.cs`，经真实本地后端及 C 子进程发布 20 MiB 文档、分页、搜索、下载校验、拒绝越权撤回、重启恢复及本人撤回；同时检查 C 端文件数量和本机未复制正文。它不打开 WPF 窗口，也不验证公网反向代理。

## 2. 服务器管理员准备

1. 使用最新[整合服务端](../server-c/README.md)，密钥、数据库、备份和共享目录位于专用服务账户控制的数据区。不要把密钥放进桌面发行包。已有部署不要重新生成密钥。首次管理员令牌和轮换输出不得进入集中日志。
2. C 服务只绑定回环，前置 HTTPS 反向代理。普通客户端只需 `/v1/enroll`、`/v1/device/authorize`、`/v1/device/status` 和 `/sharing/v1/*`。对外阻断原始端口和 `/admin/*`，另设受控管理入口。代理保留 `Authorization`、`X-Device-Id`、`X-Device-Secret` 及正确的 `Content-Length`，不要记录这些头、请求正文和搜索词。禁止改写为跳转页、压缩共享响应或缓存认证响应。暂时故障返回 5xx，不要把网关故障映射成设备撤销的 401/403。
3. 在受控签发机执行下列命令。URL 是**基址**，不加 `/v1` 或 `/sharing/v1`，示例域名必须替换；非默认签发方需加 `--issuer` 并与服务一致。只允许 HTTPS，回环地址可用 HTTP 做开发验证。

```powershell
.\.venv\Scripts\python.exe -m authority-py policy `
    --key 'D:\FinEduPrivate\signing-key.json' `
    --url 'https://pilot.example.edu' `
    --out 'D:\FinEduDistribution\pilot.token'
```

命令拒绝覆盖已有文件。只分发 `pilot.token`；通过独立可信渠道核对并固定输出的公钥。客户端不需要私钥、管理员令牌或服务器数据库。

4. 通过[受控管理接口](online-authority.md)创建用户并指定 `org`，随后为每台设备签发单次授权码。不同学校不要共用缺省 `default`。同一组织内所有成员都可下载已发布资源，不能用作个人私密文件柜。

## 3. 试用机绑定与启动

使用独立 Windows 测试账户和已预配的本机账户库，不使用默认演示口令。现有桌面角色规则为本机 `teacher` 对应远端教师，其余注册账户对应学生；远端登录名可以不同。服务端管理的身份和组织来自签名绑定，不是桌面自报的角色。本机登录口令仍由本机验证，受管在线登录另需服务器验证设备。

在将要运行桌面的同一 Windows 用户和 PowerShell 会话内执行，示例中的路径、公钥、账户和设备标签按实际替换。

```powershell
$env:FINEDU_REQUIRE_MANAGED = '1'
$env:FINEDU_MANAGED_POLICY = 'C:\FinEduPolicy\pilot.token'
$env:FINEDU_MANAGED_TRUST_KEY = '<独立核对过的签发公钥 Base64URL>'
.\.venv\Scripts\python.exe -m backend.remote_authority enroll --username pilot_student --label pilot-pc-01
```

在终端提示时输入一次性授权码，不要把授权码写入脚本。绑定成功后，在**同一会话**启动：

```powershell
.\desktop\bin\Release\net8.0-windows\FinEduApp.exe
```

绑定只需一次。新终端需重新配置三个环境变量；正式试用应由受控启动器供应并保护策略、公钥和强制受管设置。未配置任何变量会进入默认本机模式，不能以此作为受管验收。若共享平台未显示“在线共享”，不要发布，先检查启动环境、签名策略和客户端版本。

## 4. 现场验收与回退

- [ ] 使用无敏感内容的文件，在两台设备上确认同组织可见、异组织不可见、仅发布者能撤回。核实作者、文件大小和摘要。
- [ ] 短期在线令牌默认 15 分钟，接近到期由本机后端刷新，不延长离线授权。分片与完成请求固定使用签发上传票据时的令牌。明确拒绝且续期成功后，桌面只在原登录会话内重新上传一次；超时或提交结果不明时先刷新列表，不自动重复发布。
- [ ] 停止测试服务，在线共享应提示不可用，不得切到本机目录。登录窗口不再选择登录方式：服务无响应时自动切换离线登录，只读本机个人资料及本人在本机发布的文件。不会自动下载或同步云端资源，原有本机文件也不会自动上传。
- [ ] 恢复连接并撤销测试设备，确认共享访问、后续在线确认和本机授权按撤销流程失效。完全断网时无法即时收到撤销，教师、学生离线上限均为 30 天。
- [ ] 验证真实域名证书、代理访问控制、日志脱敏、服务账户权限和备份恢复。以上项目未验收前只用受控测试账户，不开放正式用户数据。

停止试用时先在服务端撤销测试设备，关闭桌面，再按需要移除该设备的本机绑定。仅删除本机绑定不等于撤销服务器授权。保留用户已有资料和备份，禁止将受管账户库交给未受管启动入口。
