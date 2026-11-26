# GCP Always Free VM 部署（e2-micro + Docker Compose + Caddy）

本目录提供单台 `e2-micro`（1 GB RAM + 2 GB Swap）上的低成本常驻部署清单，镜像包含当前 `v3.19` 组合服务（`web-api` + `worker-sim`）、PostgreSQL 17 与 Caddy 自动 HTTPS。

## 架构与成本控制

- **区域与实例**：`us-west1` / `us-west1-b`，`e2-micro`（Always Free 适用区）、`30GB` `pd-standard` 磁盘、Debian 12、网络层级 `STANDARD`。
- **共享卷与单副本**：`app` 与 `runtime` 通过 Docker 命名卷共享 `/var/lib/plantops/documents`；`runtime` 固定单副本在容器内回环采集 `opc.tcp://127.0.0.1:48481`。
- **公网 HTTPS 与转发头**：Caddy 监听 `80` / `443`，使用零成本 `<VM_IP_DASHED>.sslip.io` 自动签发 Let's Encrypt 证书并转发至 `app:8080`；`app` 启用 `ASPNETCORE_FORWARDEDHEADERS_ENABLED=true` 且显式限定 `AllowedHosts`。
- **私有镜像仓库与最小权限**：使用 `us-west1-docker.pkg.dev/<PROJECT_ID>/plantops` 私有 Artifact Registry，VM 专用服务账号 `plantops-vm-sa` 仅授予该仓库的 `roles/artifactregistry.reader`。
- **防超额守则**：
  - 避免创建 Cloud SQL、Filestore、Cloud NAT 与 Cloud Load Balancer；
  - 不要保留未挂载的闲置静态 IP；
  - 在 GCP Billing 设置每月 **\$8（或 ¥1,200 日元）预算告警**（50% / 80% / 100% 通知；注意预算告警不会自动关机）。

## 安全访问 IndustrialSim 控制台（8081）

`runtime` 仅把 `8081` 绑定在 VM 本机回环 `127.0.0.1:8081`（无认证，禁止放行防火墙）。需要手动触发故障或升温场景时，通过 SSH 端口转发访问：

```powershell
gcloud compute ssh plantops-demo --zone=us-west1-b --project=project-661fda0b-adc5-4918-961 --ssh-flag="-L 8081:127.0.0.1:8081"
```

随后在本地浏览器打开 `http://127.0.0.1:8081`，参考 [Northflank 演示与场景操作](../northflank/README.md#5-访问检查场景与排查) 运行场景。

## 升级与清理

在本地构建并推送新标签后，更新 VM `/opt/plantops/.env` 中的 `WEB_API_IMAGE` 与 `WORKER_SIM_IMAGE`（保持 `PLANTOPS_INITIALIZE_DB=false`）：

```sh
cd /opt/plantops
gcloud auth print-access-token | sudo docker login -u oauth2accesstoken --password-stdin https://us-west1-docker.pkg.dev
sudo docker compose pull
sudo docker compose stop runtime
sudo docker compose run --rm --no-deps app --initialize-db
sudo docker compose up -d --wait
```

如需彻底停服并清理全部资源以避免后续任何费用：

```powershell
gcloud compute instances delete plantops-demo --zone=us-west1-b --quiet
gcloud compute addresses delete plantops-demo-ip --region=us-west1 --quiet
gcloud compute firewall-rules delete plantops-allow-web --quiet
```
