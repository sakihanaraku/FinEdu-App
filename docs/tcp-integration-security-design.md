# C 服务端 TCP 整合与安全设计（提案）

> **决策更新（2026-12-19）**：当前采用 **TLS + HTTP/1.1**，公网 TLS 在反向代理终止，C 服务端只监听回环 HTTP。本文的“自定义 TCP 消息协议”内容保留为未采用的备选方案；现行部署契约见 [TLS + HTTP/1.1 公网部署说明](tls-http11-deployment.md)。

> 状态：待 C 服务端双方确认协议字段后实施。  
> 本文记录的是“TLS 之上的自定义 TCP 消息协议”方案，不是已经完成的线上协议。

## 1. 结论

整合服务端可以改走 TCP，但不能把“TCP”理解为明文 socket。公网链路必须是：

```text
WPF 客户端
    -> 本机 Python 后端（现有本机 HTTP，仅回环）
    -> TLS 1.2+ / TCP
    -> C 整合服务端
```

推荐在 TLS 之上使用版本化、长度前缀的消息协议。HTTP 入口只保留给本机开发测试或兼容迁移，不对公网开放。

当前 `server-c` 的已知状态是：

- `server-c/README.md` 明确写明服务端“不含 TLS”；
- `server-c/unified.c` 使用 Winsock socket，并通过 `MSG_PEEK` 检查 HTTP 请求行来选择授权或共享处理器；
- 当前远程 Python 客户端仍使用 HTTP 请求；
- 因此现有原始 C 端口不能直接暴露到公网。

## 2. 不采用明文 TCP 的原因

明文 TCP 不能提供：

- 服务端身份验证；
- 传输机密性；
- 消息完整性；
- 防止中间人修改访问令牌或请求参数；
- 防止被动窃听后重放短期令牌。

把 HTTP 换成自定义 TCP 帧只能改变应用层编码，不能解决这些问题。TLS 必须位于 TCP 连接之上，并且客户端必须验证服务端证书；不得为了“联调方便”关闭证书验证。

## 3. 建议的协议分层

### 3.1 连接层

- 每条连接先完成 TLS 握手，再读取应用层帧。
- 服务端使用 Windows Schannel；客户端 Python 使用严格证书校验的 `ssl` 上下文；桌面 C# 使用 `SslStream`。
- 最低 TLS 版本由部署策略确定，默认禁止 SSL、TLS 1.0、TLS 1.1 和弱密码套件。
- 公网使用 CA 签发的服务端证书；受管部署可以在签名策略中固定证书公钥指纹（SPKI pin）。
- 管理接口不与普通用户 TCP 端口混用，优先只绑定回环、专用管理网或 VPN。

### 3.2 帧层（建议 v1）

采用固定头部加 payload，所有整数使用网络字节序（大端）：

| 字段 | 大小 | 说明 |
|---|---:|---|
| magic | 4 | ASCII `FNTC` |
| version | 2 | 协议版本，当前为 `1` |
| flags | 2 | 保留；未知标志位必须拒绝 |
| messageType | 2 | 请求或响应消息类型 |
| reserved | 2 | 必须为 0 |
| requestId | 8 | 客户端生成，响应原样返回 |
| payloadLength | 4 | payload 字节长度 |
| headerChecksum | 4 | 头部校验；或在首版固定为 0 并依靠 TLS |

首版建议将头部固定为 32 字节，`payloadLength` 上限为 1 MiB；上传文件采用单独的受限分片消息，单片上限建议 1 MiB。服务端在读取长度前先检查上限，禁止按攻击者提供的长度直接分配内存。

控制消息 payload 使用 UTF-8 JSON，以复用现有 C 服务端的令牌和数据库逻辑；文件分片 payload 使用原始字节，不做 Base64。

服务端必须正确处理：

- 半包读取；
- 粘包读取；
- 连接提前关闭；
- 长度为 0；
- 超过上限的长度；
- 未知版本、未知消息类型和未知 flags；
- 同一个 `requestId` 的重复请求。

### 3.3 消息类型（建议）

具体编号由 C 端确认后固化；下面是与现有 HTTP 路由的一一映射：

| 方向 | 消息 | 现有 HTTP 等价操作 |
|---|---|---|
| C->服务端 | `AUTH_AUTHORIZE` | `/v1/device/authorize` |
| C->服务端 | `AUTH_STATUS` | `/v1/device/status` |
| C->服务端 | `SHARING_LIST` | `GET /sharing/v1/resources` |
| C->服务端 | `SHARING_GET` | `GET /sharing/v1/resources/{id}` |
| C->服务端 | `SHARING_DOWNLOAD` | `GET /sharing/v1/resources/{id}/content` |
| C->服务端 | `UPLOAD_CREATE` | `POST /sharing/v1/uploads` |
| C->服务端 | `UPLOAD_CHUNK` | `PUT /sharing/v1/uploads/{id}/chunks/{n}` |
| C->服务端 | `UPLOAD_COMPLETE` | `POST /sharing/v1/uploads/{id}/complete` |
| C->服务端 | `SHARING_DELETE` | `DELETE /sharing/v1/resources/{id}` |

每个响应必须携带：

```json
{
  "requestId": 123,
  "status": 0,
  "error": null,
  "body": {}
}
```

错误状态至少区分：

- `401`：令牌无效、过期或设备已撤销；
- `403`：身份有效但无权访问；
- `409`：上传票据冲突或需要重建；
- `413`：帧、请求体或分片超过限制；
- `422`：字段或哈希不合法；
- `503`：服务不可用；
- `504`：服务端依赖超时；
- `599`：结果不确定，客户端不得自动重复提交。

## 4. 鉴权与账户隔离

- 在线共享仍只接受短期 `accessToken`，不接受长期离线 `license`。
- 每条需要权限的消息都必须携带 access token；服务端每次请求重新验签并查库复核撤销、设备、`sub`、`role` 和 `org`。
- 不向远端发送本机 `X-FinEdu-Session`、`X-FinEdu-Auth`、DPAPI 密文、账户口令或模型密钥。
- 本机离线模式继续只读当前 Windows 用户/本地账户自己的资源，不因为 TCP 服务不可用而自动切换到本机共享或其他账户。
- token 不写入日志；日志只记录稳定的请求 ID、用户稳定 ID 的不可逆摘要、消息类型、结果和耗时。
- 若启用 mTLS，客户端证书只能作为设备层附加证明，不能替代 `sub`、组织和角色授权。

## 5. 上传与重连语义

上传仍使用创建票据、分片、完成三步模型：

1. `UPLOAD_CREATE` 返回 upload ID、允许的分片大小、总长度和服务端过期时间；
2. `UPLOAD_CHUNK` 必须带 upload ID、chunk index、offset、chunk length 和 SHA-256；
3. `UPLOAD_COMPLETE` 校验连续片号、总长度、整文件哈希和票据所有权后原子发布。

断线时：

- 未确认的分片可以按分片状态查询后继续；
- `401` 且在线续期成功时，客户端只允许在原登录会话内重建整单一次；
- `409`、超时或 `599` 不得直接重复完成请求；
- 完成结果不明确时，先查询票据或资源状态，不能假设发布成功或失败；
- 服务端不得在校验完成前将临时文件列入资源列表。

## 6. 网络和资源限制

服务端至少需要：

- 每 IP、设备和账户的并发连接上限；
- TLS 握手超时、首帧超时、读超时、写超时和空闲超时；
- 单连接累计读取上限；
- 全局活动连接上限；
- 对错误帧、无效令牌和重复请求的速率限制；
- 连接关闭时释放所有帧缓冲和临时上传句柄；
- 数据库目录、密钥目录和共享目录分权；
- 公网端口与管理端口隔离，并由防火墙限制来源。

## 7. 迁移顺序

1. 先由 C 端确认 TLS 终止位置、证书方案、帧格式、消息编号、最大帧、错误码和上传语义。
2. 在 `server-c` 新增独立的 `tcp_protocol.c/.h` 和 TLS 连接层；现有 HTTP 处理器先保留为回环兼容入口。
3. 将 Python `backend/remote_authority.py` 与 `backend/remote_sharing.py` 抽象为传输无关接口，再增加 `remote_tcp.py`。
4. 桌面端继续只调用本机 Python 后端，不把远端 token 或 TCP 细节放入 WPF。
5. 增加半包、粘包、恶意长度、TLS 证书失败、重连、服务端重启、令牌过期、设备撤销、跨组织访问和上传中断测试。
6. 公网试用前关闭原始 HTTP 远程入口；只开放 TLS TCP 端口，并完成真实证书、域名、防火墙和日志脱敏验收。

## 8. 当前阻塞项

在下列字段确认前，不应直接改写 Python 和 C# 客户端，否则很容易造成三端协议不兼容：

- TCP 是自定义帧，还是“TCP 上继续说 HTTP”；
- TLS 由 C 服务端终止，还是由前置代理终止；
- 帧头具体字节布局和字节序；
- 消息编号、请求 ID 和错误码；
- payload 是 JSON、CBOR 还是其他编码；
- 最大帧、分片大小和总响应上限；
- 长连接/单请求连接、心跳、重连和幂等规则；
- 客户端证书是否强制；
- 公网端口、证书名称和证书轮换方式。
