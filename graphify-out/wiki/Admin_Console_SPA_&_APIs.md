# Admin Console SPA & APIs

> 48 nodes · cohesion 0.08

## Key Concepts

- **Core Zone, Role & Overview Controller** (18 connections) — `src/LocalEdition.Server/wwwroot/admin.html`
- **Local Edition Admin Console SPA (本地服管理后台)** (17 connections) — `src/LocalEdition.Server/wwwroot/admin.html`
- **Save Snapshot & Backup Controller** (10 connections) — `src/LocalEdition.Server/wwwroot/admin.html`
- **Operator Mail & Weekly Schedule Controller** (9 connections) — `src/LocalEdition.Server/wwwroot/admin.html`
- **Client App State, Formatting & Fetch API Layer (app / api / apiPost / zoneQuery)** (9 connections) — `src/LocalEdition.Server/wwwroot/admin.html`
- **Live Marquee & Festival Notice Controller** (8 connections) — `src/LocalEdition.Server/wwwroot/admin.html`
- **Batch Resource & Currency Queue Controller** (7 connections) — `src/LocalEdition.Server/wwwroot/admin.html`
- **Voucher Issuance Controller** (7 connections) — `src/LocalEdition.Server/wwwroot/admin.html`
- **Login Multi-Page Announcement Controller** (6 connections) — `src/LocalEdition.Server/wwwroot/admin.html`
- **Idempotent Operation & Pending-Request Retry (opId / batchId)** (5 connections) — `src/LocalEdition.Server/wwwroot/admin.html`
- **Partner Roster Controller** (4 connections) — `src/LocalEdition.Server/wwwroot/admin.html`
- **Topbar Zone & Role Selector (header.topbar)** (4 connections) — `src/LocalEdition.Server/wwwroot/admin.html`
- **POST /admin/api/operator-mail/freeze** (3 connections) — `src/LocalEdition.Server/wwwroot/admin.html`
- **Loopback-Only Admin Boundary & Client Relogin Sync** (3 connections) — `src/LocalEdition.Server/wwwroot/admin.html`
- **Server-Wide Items & Operator Mail View (全服发物品 / 运营邮件)** (3 connections) — `src/LocalEdition.Server/wwwroot/admin.html`
- **Notice Management View (公告管理)** (3 connections) — `src/LocalEdition.Server/wwwroot/admin.html`
- **Role Overview & Hero Level View (角色总览与等级)** (3 connections) — `src/LocalEdition.Server/wwwroot/admin.html`
- **Currencies & Bag Items Batch View (货币与背包道具)** (3 connections) — `src/LocalEdition.Server/wwwroot/admin.html`
- **POST /admin/api/operator-mail/confirm** (2 connections) — `src/LocalEdition.Server/wwwroot/admin.html`
- **POST /admin/api/operator-mail/schedule** (2 connections) — `src/LocalEdition.Server/wwwroot/admin.html`
- **GET /admin/api/roles/{roleId}/hero** (2 connections) — `src/LocalEdition.Server/wwwroot/admin.html`
- **GET /admin/api/roles/{roleId}/partners** (2 connections) — `src/LocalEdition.Server/wwwroot/admin.html`
- **GET/POST /admin/api/roles/{roleId}/resources** (2 connections) — `src/LocalEdition.Server/wwwroot/admin.html`
- **GET /admin/api/roles** (2 connections) — `src/LocalEdition.Server/wwwroot/admin.html`
- **Atomic Batch Resource & Currency Staging Queue** (2 connections) — `src/LocalEdition.Server/wwwroot/admin.html`
- *... and 23 more nodes in this community*

## Relationships

- No strong cross-community connections detected

## Source Files

- `src/LocalEdition.Server/wwwroot/admin.html`

## Audit Trail

- EXTRACTED: 74 (87%)
- INFERRED: 11 (13%)
- AMBIGUOUS: 0 (0%)

---

*Part of the graphify knowledge wiki. See [index](index.md) to navigate.*