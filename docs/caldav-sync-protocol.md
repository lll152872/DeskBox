# CalDAV 同步协议（DeskBox / 云端 personagent / 手机 TaskDav 共用）

本文件是三个客户端之间的契约。改任何一边之前先读这里，改完同步更新。

## 服务器

| 项 | 值 |
|---|---|
| 服务端 | Radicale 3.x，公网 `https://39.105.206.31:8443/`（自签，SAN 含 IP） |
| 本机直连 | `http://127.0.0.1:5232/`（Radicale 只监听回环，不经过 nginx） |
| 认证 | HTTP Basic，账号 `yuyu` |
| 主日历 | `/yuyu/personal/`（VEVENT） |
| 冲突信箱 | `/yuyu/conflicts/`（VTODO） |
| 证书指纹 | `05:CD:39:40:9E:A7:A5:4F:29:46:47:A2:0B:27:C0:B1:17:09:48:93:A4:8E:49:68:9F:5C:07:36:51:83:2E:99`（SHA-256，TOFU 后固定） |

三个写者：DeskBox、手机 TaskDav、云端脚本（课表生成 + agent）。

## 时间语义（最容易错的一条）

`DTSTART:20261211T095500`（**无 `Z`、无 `TZID`**）是 floating time：按“看的人所在时区”的墙钟解释，
**不是 UTC**。云端课表生成器写的就是这种格式，35 条课表全部如此。
把它当 UTC 会让整张课表偏移 8 小时。

规则：

- 无 Z 无 TZID → 本地墙钟；写回时也必须保持无 Z
- 结尾 `Z` → UTC；写回保持 `Z`
- `TZID=...` → 该时区墙钟；写回保持同一 TZID
- `VALUE=DATE` → 全天；写回保持 `VALUE=DATE`，`DTEND` 是**排他**的（次日 00:00）

## 写入规则

1. **只打补丁，不重建事件体。** 更新时必须基于服务器原始 block 逐属性替换，保留
   `VALARM`、`X-*`、`CREATED`、`LAST-MODIFIED` 以及其他客户端写的未知属性。
   重建会把它们静默丢掉，TaskDav 的历史事故即由此产生。
2. `SEQUENCE` 每次更新 +1；`DTSTAMP` 刷新为当前 UTC。
3. 更新必须带 `If-Match: "<etag>"`；新建带 `If-None-Match: *`。
4. **412 不是重试信号。** 收到 412 必须走冲突上报，禁止“去掉条件头再 PUT 一次”。
5. `href` 是权威标识：通常是 `<percent-encoded UID>.ics`，UID 里可能含 `@`。不要自己拼文件名。
6. 删除用带 `If-Match` 的 `DELETE`；412 同样走冲突上报，不得硬删。

## 三态判定

每个 UID 独立判断，需要在本地记录「上次成功写入的 etag 和内容」：

```
server_etag == 上次写入后的 etag
    服务器没动过 → 本地有变化就推；没变化跳过
server_etag != 上次写入后的 etag
    本地也没变 → 只拉取（接受对方改动）
    本地也变了 → 冲突：不推不拉，写冲突单
```

只靠 `If-Match` 不够：课表这类事件是脚本重建的，etag 每次取到都是最新值，条件请求永远命中。

## 冲突单格式

冲突写进 `/yuyu/conflicts/`，一条 VTODO，文件名 `conflict-<percent-encoded UID>.ics`：

```
BEGIN:VTODO
UID:conflict-<原 UID>
DTSTAMP:<UTC 时间戳>
SUMMARY:[冲突] <原标题>
STATUS:NEEDS-ACTION
PRIORITY:1
RELATED-TO:<原 UID>
X-DESKBOX-CONFLICT:1
CATEGORIES:caldav-conflict
DESCRIPTION:冲突事件: <标题>\nUID: <原 UID>\n===== BASE =====\n...\n===== LOCAL =====\n...\n===== REMOTE =====\n...
END:VTODO
```

约束：

- **同一 UID 只保留一条**，重复冲突覆盖同一条（幂等），不许堆叠
- **BASE** = 上次同步时的公共版本，**LOCAL** = 触发方的本地改动，**REMOTE** = 服务器当前版本
- 清理责任在 AI：合并后 PUT 正确事件，再 `DELETE` 这条 VTODO
- 三端都不得自行删除冲突单；本地改动在冲突期间保持 dirty，不能因为上报失败就丢弃

## 增量与缓存

服务端没有 `sync-token`，增量只能靠 `PROPFIND Depth:1` 取全部 `getetag` 做比对，
etag 未变的一律不 GET。实测 35 条一次 PROPFIND 几十毫秒。

拉取写本地镜像时必须**合并写回**：以本地现有条目为底，只替换本次真正拉到的 UID。
用「本次拉到的部分」整体覆盖文件，会在增量拉取下退化成清库。

## 已知边界

- RRULE 读支持 `DAILY/WEEKLY/MONTHLY/YEARLY` + `INTERVAL/COUNT/UNTIL/BYDAY`；不支持的规则只返回主事件，不假装展开
- 写只支持「改整个系列」，不支持 `RECURRENCE-ID` 单次例外
- 不做三方自动合并；冲突一律交 AI 裁决
- `DESCRIPTION` 里出现 `[zot:alarm]` 表示云端要弹全屏闹钟，各端必须原样保留
