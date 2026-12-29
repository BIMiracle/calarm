# 自托管 Calarm

仅在一台电脑上使用日历和提醒，无需部署服务端。需要更新调休数据或在多台电脑之间同步提醒时，可以从同一个仓库部署 `backend/`。服务端使用 SQLite，首次运行会创建目录和表。每台客户端都需要填写管理员提供的 API 地址。

## 选择安装方式

**从源码构建** 需要 Rust 1.94 或更高版本和本机 C 编译工具。在仓库根目录运行以下命令，保留根目录的 Cargo 文件、`backend/`、`contracts/` 和 `LICENSE`。

```sh
cargo test --locked --workspace
cargo build --locked --release -p calarm-server
```

同机试用可运行 `cargo run --locked --release -p calarm-server`。访问 `http://127.0.0.1:39361/health` 检查状态。运行中的接口说明位于 `/v1/openapi.json`。客户端选择“设置 → 账号与同步 → 连接服务器”后可使用预填的本机回环地址。回环地址只适用于服务器与客户端在同一台电脑上的情况。

**从 GitHub Actions 下载** 可在默认分支中手动运行 **Build Calarm**。Linux x64 构建环境为 Ubuntu 24.04。对照运行摘要核对 `Calarm-server-Linux-x64.tar.gz` 的 SHA-256，在新的空目录中解压。旧系统若缺少兼容的动态库，请直接在目标系统上从源码构建。

```sh
sha256sum Calarm-server-Linux-x64.tar.gz
tar -xzf Calarm-server-Linux-x64.tar.gz
```

## Linux 常驻服务

以下步骤适用于使用 systemd 的新主机。在仓库根目录或已核验的安装包目录中操作。已有实例请先核对路径和用户，备份并停止旧服务，避免覆盖原有配置。不要同时运行试用进程和常驻服务。

```sh
# 源码构建使用此路径。若从压缩包安装，改成 binary=./calarm-server
binary=./target/release/calarm-server
sudo useradd --system --user-group --home-dir /var/lib/calarm --no-create-home --shell /usr/sbin/nologin calarm
sudo install -m 0755 "$binary" /usr/local/bin/calarm-server
sudo install -m 0644 deploy/calarm.service /etc/systemd/system/calarm.service
sudo systemctl daemon-reload
sudo systemctl enable --now calarm.service
curl --fail http://127.0.0.1:39361/health
```

健康检查应返回 `"status":"ok"`。如未启动，使用 `sudo journalctl -u calarm.service -n 50` 查看原因。[服务示例](../deploy/calarm.service)通过 [StateDirectory](https://www.freedesktop.org/software/systemd/man/latest/systemd.exec.html) 管理专用目录，限制为服务用户访问。客户端地址与数据库都无需写入源码。

## 持久化配置

| 环境变量 | 默认值 | 用途 |
| --- | --- | --- |
| `CALARM_LISTEN` | `127.0.0.1:39361` | 仅允许回环监听 |
| `CALARM_DATA_DIR` | `data` | 存放 `calarm.sqlite3` 和 SQLite 辅助文件 |
| `CALARM_BACKUP_DIR` | `backups` | 存放通过完整性校验的备份 |

默认目录相对于进程工作目录。正式运行时推荐在源码目录外设置专用绝对路径，并让服务进程及管理命令使用相同的工作目录、账号和配置。不要将个人数据库、日志、邀请码或会话文件放进版本库或发布包。

## 邀请注册

使用上面的 systemd 服务时，执行以下命令生成邀请码。

```sh
sudo -u calarm env CALARM_DATA_DIR=/var/lib/calarm /usr/local/bin/calarm-server invite example-user
```

使用 Cargo 在本机试用时，在另一个终端切换到相同的工作目录，使用与服务进程相同的 `CALARM_DATA_DIR`。

```sh
cargo run --locked --release -p calarm-server -- invite example-user
```

标签用于管理员识别邀请。返回的 `invite` 值一次有效，24 小时后失效。通过私密渠道交给受邀人，避免将输出保存到共享日志。用户在客户端设置好服务器地址后，通过“登录 / 邀请注册”创建账号。其他设备使用同一账号登录即可。

## 跨设备连接

使用同一主机上的 HTTPS 反向代理，保持应用只监听回环地址。可将 [Nginx 示例](../deploy/nginx-location.conf) 中的 `location` 放入已有 HTTPS 站点的 `server` 区块。在 [proxy_pass](https://nginx.org/en/docs/http/ngx_http_proxy_module.html#proxy_pass) 地址末尾保留斜杠，去掉应用入口的 `/calarm-api/` 前缀。保留认证、版本和幂等请求头，为 `/v1/events` 关闭缓冲并允许长连接。

将下面的示例域名替换为自己的域名。使用其他反向代理时按等价规则配置即可。

```sh
sudo nginx -t && sudo systemctl reload nginx
curl --fail https://calendar.example.com/calarm-api/health
```

在客户端“设置 → 账号与同步 → 连接服务器”中填写 `https://calendar.example.com/calarm-api/`。不要包含 `health`、查询参数或登录凭据。客户端先检查服务状态，通过后才会切换。连接后可读取公开日历，登录后可同步账号提醒。本机提醒始终单独保存在原电脑。需要测试公开日历时可指定自己的服务地址。

```powershell
./ops/verify-public-calendar.ps1 -BaseUrl 'https://calendar.example.com/calarm-api/'
```

## 备份与恢复

在同一环境中执行备份命令。它使用 SQLite `VACUUM INTO` 生成一致副本，并执行完整性校验。systemd 示例使用以下命令。

```sh
sudo -u calarm env CALARM_DATA_DIR=/var/lib/calarm CALARM_BACKUP_DIR=/var/lib/calarm/backups /usr/local/bin/calarm-server backup
```

Cargo 试用环境使用以下命令。

```sh
cargo run --locked --release -p calarm-server -- backup
```

备份包含账号、设备、私人提醒和认证相关数据。限制备份访问权限，自行安排加密、异地保存和保留期限。

恢复前先停止服务并保留原数据目录。在新的空目录中将校验过的备份命名为 `calarm.sqlite3`，不要混入旧数据库的 WAL 或 SHM 文件。将 `CALARM_DATA_DIR` 指向新目录，确保服务用户有读写权限。使用示例服务时还要相应调整 `StateDirectory` 和备份路径。启动后检查健康状态和同步结果，验证通过之前保留原目录以便回退。
