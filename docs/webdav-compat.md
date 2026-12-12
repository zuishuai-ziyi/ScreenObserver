# WebDAV 兼容性（webdav-compat.md）

## 上传协议实现

ScreenObserver 只使用四个标准 WebDAV 动词，按以下顺序调用：

| 动词 | 用途 | 兼容性处理 |
|---|---|---|
| `MKCOL` | 创建设备/日期目录 | 405 / 301 / 409 视为"已存在"，幂等 |
| `PUT` | 流式上传段文件 / manifest / 缩略图 | 标准；Content-Length 已知 |
| `PROPFIND Depth:0` | 远端大小校验（`verify=size`） | 解析 `getcontentlength`；服务器返回非 207 时告警降级为 `verify=none` |
| `DELETE` | 仅"连接测试"用 | 测试临时目录自清理；v1 不启用远端清理 |

## 已验证/预期兼容的服务端

| 服务端 | 状态 | 备注 |
|---|---|---|
| Nextcloud | 预期兼容 | 使用应用密码（App Password）而非登录密码 |
| 坚果云 | 预期兼容 | 需使用"应用密码" |
| Synology NAS | 预期兼容 | DSM WebDAV Server 需启用 HTTPS |
| AList | 预期兼容 | WebDAV 代理模式 |
| IIS WebDAV | 预期兼容 | MKCOL 已存在时返回 405 |

> 连接测试（设置页 / `soctl doctor`）执行完整四步自检：MKCOL 临时目录 → PUT 小文件 → PROPFIND 比对 → DELETE 清理。

## TLS

- 默认严格校验证书链
- 自签证书（NAS 常见）：设置页填入证书 **SHA-256 指纹**（十六进制），仅信任匹配指纹的证书；不提供"忽略所有证书错误"选项

## 上传结构

```
{server}/
  {deviceId}/
    {yyyyMMdd}/
      <段文件>.mp4  <同名>.jpg  manifest.json
```

## 行为细节

- 上传并发固定为 1（串行），规避部分服务端对并发 PUT 的兼容问题
- 失败重试：指数退避（默认 30 s 起、上限 15 min、无限次）；网络恢复事件将退避重置
- 校验方式：`verify=size`（PROPFIND 远端字节数比对）；`verify=none` 跳过
- 上传模式（即时/会话后/手动/关闭）运行期热切换，队列持久化于 SQLite，进程崩溃不丢任务
