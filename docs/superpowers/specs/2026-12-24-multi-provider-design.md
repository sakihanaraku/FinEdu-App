# 多提供商选择（DeepSeek + 自定义）设计

日期：2026-12-24　状态：已批准（含 2026-12-24 多模态补充），按此实现

## 目标
设置页提供提供商选择：DeepSeek（保持现状）与自定义（OpenAI 兼容接口）。自定义用统一风格的模态弹窗填写
显示名称、Base URL、API Key、当前登录密码，并从服务拉取模型列表后勾选要启用的模型及其输入模态。
两份配置都加密保存，可随时切换当前使用的提供商。

## 存储
- `account_credentials` 表主键本就是 `(username, provider)`，不再写死 provider：
  - `deepseek` 行保持原样（环境变量 `FINEDU_DEEPSEEK_KEY` 与旧 `secret.dpapi` 迁移逻辑不变）。
  - `custom` 行保存整份配置的加密 JSON：`{v:2, name, baseUrl, key, models:[{id, name, input:[text,image,file]}]}`。
  - `preference` 行保存当前使用的提供商（按账户隔离；演示账户共用目录，不能用共用文件）。
- 新增 `seal_blob` / `unseal_blob`：同一套 DPAPI + 登录口令派生熵，不做 8–512 位密钥格式校验，改为 8 KB 上限。
- 不升 `SCHEMA_VERSION`。

## 校验
- Base URL：仅 http/https；非回环主机必须 https；禁止 userinfo、查询串、片段；去掉结尾斜杠与误填的
  `/chat/completions`、`/models` 后缀；长度 ≤ 256。
- 显示名称：1–40 个可打印字符。
- 自定义 API Key：1–512 位可打印 ASCII（比 DeepSeek 的 8 位下限更宽）；掩码最多显示一半，避免短密钥被掩码泄露。
- 模型：必须来自 `GET {base}/models`（拉不到列表不能保存）；每个启用模型的输入模态必须含 text，
  可选 image / file；输出固定为文本；最多 200 个。

## 调用路由
`agent.py` 中 `key: bytes` 改为 `Provider` 值对象（kind / base_url / key），地址由 base_url 拼出：
- DeepSeek：行为不变（`thinking`、`reasoning_effort`、`stream_options`、Files API、多模态）。
- 自定义：`POST {base}/chat/completions`，请求体不带 `thinking` / `reasoning_effort` / `stream_options`；
  `follow_redirects=False`；模型目录来自用户保存的启用列表与声明的模态，不联网；
  图片内联 `image_url` data URL，文件内联 OpenAI 标准 `file.file_data`，模型不支持时由服务报错。
- 错误文案按 provider 分开；密钥脱敏对自定义同样生效。
- 模型目录缓存按 (provider, base_url, key) 复用，不能跨凭据复用。

## 接口
- `GET /status`：保留原 DeepSeek 字段，新增 `active` 与 `custom` 摘要（name / baseUrl / masked / source /
  updatedAt / loadError / models 数量与已启用模型列表）。
- `POST /provider/custom/models`：用未保存的 Base URL + 密钥（或已保存配置）拉取候选模型列表。
- `PUT /provider/custom`、`DELETE /provider/custom`：需登录密码；任务进行中 409。
- `POST /provider/custom/test`：请求 `GET {base}/models` 验证配置。
- `POST /provider/select`：切换当前提供商；目标未配置或任务进行中时 409。
- `GET /models`：自定义返回已启用模型目录，不联网。

## 界面
- `KeySettings` 顶部为提供商选择（DeepSeek / 自定义），下方显示选中项详情；DeepSeek 详情沿用现有内嵌流程。
- 自定义详情：摘要 + 「配置」「移除」「测试连接」「设为当前使用」。
- 新增模态弹窗 `ProviderDialog`，样式与 `RenameWindow` / `SettingsWindow` 一致：显示名称、Base URL、
  API Key、当前登录密码；「获取模型列表」后以表格逐个模型勾选 文本 / 图片 / 文件 输入（文本必选）。
- 登录页注册时的选填密钥仍为 DeepSeek。

## 测试
- Python：provider 行读写与加解密、Base URL 校验、模型列表解析、四个新接口、自定义路由（mock transport
  断言地址、请求体与内联附件）、密钥不泄露。
- 桌面：提供商切换与弹窗字段断言；Debug/Release 构建。

## 已知限制
自定义提供商不发送 `stream_options`，用量统计可能缺失；上下文窗口与输出上限未知，界面不显示；
输出仅支持文本。
