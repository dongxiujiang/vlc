# VaultMedia 下载站部署

域名为 `vlc.dongxiu.fun`。此配置适用于 Linux 服务器上直接运行的 Nginx。Docker 负责静态页面和两个下载文件，默认仅在宿主机的 `127.0.0.1:8088` 提供服务。

## 使用部署包

将 `VaultMedia-download-site.tar.gz` 复制到服务器，在保存该文件的目录运行以下命令。需要 Docker Engine 和 Compose v2。

```sh
tar -xzf VaultMedia-download-site.tar.gz
cd vaultmedia-downloads
(cd downloads && sha256sum -c SHA256SUMS.txt)
docker compose up -d
docker compose ps
curl -fI http://127.0.0.1:8088/
curl -fI http://127.0.0.1:8088/downloads/VaultMedia.apk
curl -fI http://127.0.0.1:8088/downloads/VaultMedia-Windows-x64.zip
```

如果 8088 已占用，在 Compose 文件旁的 `.env` 中设置 `DOWNLOAD_PORT=8089` 等空闲端口，同时更新宿主机 Nginx 的 `proxy_pass`。

## 接入现有 Nginx

将域名的 A 记录指向服务器公网 IPv4。使用 IPv6 时，AAAA 记录也应指向提供此服务的地址。已有 HTTPS 站点请将 [示例](host-nginx.conf.example) 的 `location /` 合入该域名的现有 server 块，并沿用现有证书。新站点可先使用示例的 HTTP 配置，然后通过服务器现有的证书管理方式为该域名启用 HTTPS。

```sh
# 新站点示例，适用于现有 Nginx 已经 include /etc/nginx/conf.d/*.conf 的服务器
sudo cp -i host-nginx.conf.example /etc/nginx/conf.d/vlc.dongxiu.fun.conf
sudo nginx -t && sudo nginx -s reload
curl -fI -H 'Host: vlc.dongxiu.fun' http://127.0.0.1/
# DNS 与 HTTPS 配好后，在外网验证首页和断点下载
curl -fI https://vlc.dongxiu.fun/
curl -fsS -r 0-15 -D - -o /dev/null https://vlc.dongxiu.fun/downloads/VaultMedia.apk
```

最后一条请求应返回 `206 Partial Content`。如果现有 Nginx 也运行在 Docker 容器内，将两个服务接到同一个用户定义的 Docker 网络，并将上游改成下载服务在该网络中的名称和端口，例如 `http://downloads:8080`。

## 从源码重新打包

在项目根目录完成 Windows 和 Android 构建后，用 Python 3.9 或更高版本运行以下命令。打包保留 Windows 的 VLC 插件、依赖和子目录，同时生成两个下载文件的 SHA-256。部署包写在项目目录外。

```powershell
py -3 tools/package-download-site.py ../VaultMedia-download-site.tar.gz
```

更新时在服务器上解压新包，检查校验值，执行 `docker compose up -d`。若同时修改了容器内的 Nginx 配置，执行 `docker compose exec -T downloads nginx -t && docker compose restart downloads`。部署包自带安装文件，可直接用于首次安装或更新。
