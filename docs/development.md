# 开发和测试

先阅读[快速开始](../README.md#快速开始)。以下命令适用于 Windows PowerShell，请在仓库根目录执行。使用独立的开发副本，避免把真实账户、课堂材料和服务密钥放入测试目录。

## 本地构建

```powershell
python -m venv .venv
.\.venv\Scripts\python.exe -m pip install -r backend\requirements.txt
dotnet build desktop\FinEduApp.csproj -c Release
```

日常启动使用 [Start.cmd](../Start.cmd)。桌面端使用 WPF，本机业务层使用 Python。只有需要测试集中授权或共享服务时，才需要另行配置[服务端](../server/README.md)。

## 测试

以下命令运行会话、学习、教学项目、回收站等后端测试。使用测试目录中的合成数据与本机模拟服务。

```powershell
.\.venv\Scripts\python.exe -B -m unittest discover -s tests -p "test_round2*.py"
```

桌面回归项目包括 [Round2Checks](../tests/Round2Checks)、[DrawerChecks](../tests/DrawerChecks) 和 [DesktopChecks](../tests/DesktopChecks)。运行桌面测试前请退出 FinEdu，并使用单独的 Windows 测试环境。部分交互测试需要可见桌面或会使用输入设备。发布包启动测试需要单独准备打包目录，见[启动器说明](../packaging/round2/README.md)。

## 提交问题

请附上系统版本、显示缩放比例、账户角色、复现步骤、预期结果和实际结果。建议用示例题复现。请勿附带密钥、密码、令牌、本地数据库、真实学生资料或完整运行目录。

## 接口与部署

- [本地服务边界](local-server-architecture.md)和[会话与整理本接口](studio-api.md)
- [共享平台接口](sharing-api.md)和[统一服务接入](unified-pilot.md)
- [离线授权与本地问答](offline-auth.md)和[线上授权](online-authority.md)
- [第三方依赖](../THIRD_PARTY_NOTICES.md)和[许可](../LICENSE)
