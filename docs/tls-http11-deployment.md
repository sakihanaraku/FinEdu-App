# TLS + HTTP/1.1 公网部署说明

## 已确认的方案

本项目远程整合链路采用：

```text
WPF
  -> 本机 Python FastAPI（仅监听 127.0.0.1）
  -> HTTPS（TLS）反向代理
  -> C 整合服务端 HTTP/1.1（仅监听 127.0.0.1）
```

这里的“TCP”指 TCP 作为传输层；公网使用 HTTPS，即 TLS 保护的 HTTP/1.1。不会把自定义明文 TCP 端口直接暴露给公网，也不要求客户端改写成自定义二进制协议。

### 无备案阶段的高位端口

如果当前公网入口不能使用 443，可以把反向代理的 TLS 监听端口改为例如 `18443`：

```text
https://pilot.example.edu:18443
    -> reverse proxy TLS
http://127.0.0.1:8787
    -> FinEdu C server
```

高位端口只改变监听端口，不改变 TLS、证书、域名校验、鉴权和访问控制；也不能把端口调整理解为备案豁免。是否可以对外提供具体互联网信息服务，应由部署主体、云厂商和所在地主管部门确认。工信部现行规则对经营性互联网信息服务实行许可制度、对非经营性互联网信息服务实行备案制度；未履行相应手续不得从事相应互联网信息服务。citeturn465938search1turn465938search5

因此，未完成备案时建议只做受控联调：使用测试域名或受控访问源、限制防火墙来源、禁止开放管理接口，并不要把它当成正式公网发布。

当前 C 服务端继续负责现有 HTTP 路由和鉴权语义。TLS 在反向代理终止，代理到 C 服务端的上游连接仍然只能走回环地址。这样可以复用现有的授权、共享、上传和错误码实现，同时避免在两套 C HTTP 处理器中分别维护 TLS 读写状态机。

## C 服务端启动约束

`server-c` 默认只允许绑定回环地址。现在如果使用 `--host` 绑定非回环 IPv4，服务端会拒绝启动，因为该端口是明文 HTTP：

```text
error: refusing plaintext HTTP on a non-loopback address; terminate TLS in a reverse proxy or pass --allow-insecure-http only for isolated testing
```

`--allow-insecure-http` 只用于隔离测试网，不得用于公网或生产网络。

推荐启动：

```powershell
.\server-c\start-server.bat --host 127.0.0.1 --port 8787
```

## 反向代理要求

公网代理必须满足以下条件：

- 监听 443 或经防火墙允许的 TLS 端口；
- 使用真实域名证书，客户端必须验证证书链和主机名；
- 上游只连接 `http://127.0.0.1:8787`；
- 不把 `/admin/*` 暴露给普通公网入口，管理接口应放在 VPN、专用管理入口或来源 ACL 后；
- 保留 `Authorization`、`X-Device-Id`、`X-Device-Secret` 和请求体长度；
- 禁止重定向认证请求；
- 禁止缓存任何授权、设备状态或共享响应；
- 不记录访问令牌、设备密钥、DPAPI 密文、请求正文或查询词；
- 对上传请求设置至少 20 MiB 的请求体上限，并禁止分块传输转发；
- 上游失败返回 5xx，不要把代理故障伪装成 401/403；
- 限制单 IP、单设备和全局并发连接数。

## Nginx 配置模板

下面是部署方模板，域名、证书路径和管理员来源网段必须替换后才能使用：

```nginx
server {
    listen 443 ssl;
    server_name pilot.example.edu;

    ssl_certificate     C:/FinEdu/tls/pilot.example.edu/fullchain.pem;
    ssl_certificate_key C:/FinEdu/tls/pilot.example.edu/privkey.pem;
    ssl_protocols TLSv1.2 TLSv1.3;
    ssl_session_tickets off;

    client_max_body_size 20m;
    proxy_request_buffering off;
    proxy_http_version 1.1;
    proxy_set_header Host $host;
    proxy_set_header Connection close;
    proxy_set_header Authorization $http_authorization;
    proxy_set_header X-Device-Id $http_x_device_id;
    proxy_set_header X-Device-Secret $http_x_device_secret;
    proxy_set_header Content-Length $http_content_length;
    proxy_set_header Transfer-Encoding "";
    proxy_redirect off;

    location /admin/ {
        allow 10.0.0.0/8;
        allow 192.168.0.0/16;
        deny all;
        proxy_pass http://127.0.0.1:8787;
    }

    location / {
        proxy_pass http://127.0.0.1:8787;
    }
}
```

代理日志必须使用脱敏格式。至少不要输出 `Authorization`、`X-Device-Secret`、请求体、查询参数和响应正文。

## 客户端策略

受管策略中的 `authorityUrl` 必须是 `https://`。唯一允许的明文例外是本机 `127.0.0.1`/`localhost` 集成测试地址。Python 客户端继续关闭环境代理、禁止重定向并使用系统证书验证；WPF 不直接持有远端管理凭据，也不直接连接 C 公网端口。

## 公网验收清单

- [ ] 用真实域名访问 HTTPS，证书主机名和链校验通过；
- [ ] 明文 `http://公网域名` 不被接受或被防火墙拒绝；
- [ ] `http://非回环:8787` 的 C 服务端启动被拒绝；
- [ ] `/admin/*` 不可从普通公网来源访问；
- [ ] 代理不跟随重定向、不缓存鉴权响应、不记录敏感头；
- [ ] access token 过期、设备撤销、跨组织访问和上传重传语义保持原有测试结果；
- [ ] C 服务端、Python 后端和桌面端日志均不出现 token、设备密钥或 DPAPI 密文；
- [ ] 服务端故障不会自动切回本机共享；
- [ ] 离线模式仍只读当前本机账户的本地资源。
