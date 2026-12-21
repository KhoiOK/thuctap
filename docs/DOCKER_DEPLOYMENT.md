# Docker Deployment Guide

This repository builds the API and Web images from the **repository root**. The folder is `SRC/` (uppercase) — Linux, Docker and Render are case-sensitive.

## Local / Docker Compose

```powershell
docker compose config
docker compose up -d
```

Compose build settings (already in `docker-compose.yml`):

| Service | Build context | Dockerfile |
|---|---|---|
| `api` | `.` (repository root) | `SRC/UserManagement.Api/Dockerfile` |
| `web` | `.` (repository root) | `SRC/UserManagement.Web/Dockerfile` |
| `paddleocr` | `./services/paddleocr` | `Dockerfile` in that folder |

Manual builds, from the repository root:

```powershell
docker build -f SRC/UserManagement.Api/Dockerfile -t user-management-api .
docker build -f SRC/UserManagement.Web/Dockerfile -t user-management-web .
```

**Do not** set the context to `SRC/UserManagement.Api` or `SRC/UserManagement.Web`. Both Dockerfiles copy the other project during restore/build. A wrong context produces:

```
/SRC/UserManagement.Api: not found
/SRC/UserManagement.Web: not found
```

The root `.dockerignore` excludes `**/bin/`, `**/obj/`, local secrets and logs but **does not ignore `SRC/`**. The generated `obj/` from the restore stage is copied into the publish stage inside the Dockerfile, so the build works even though local `obj/` folders are excluded from the build context.

## Render Dashboard configuration

Render does not use a committed `render.yaml` in this repository. Configure each service in the Render Dashboard. For a **Docker** service, the important fields are:

### API service

| Dashboard field | Value |
|---|---|
| Environment | Docker |
| Build / Image source | Repository (connect `KhoiOK/thuctap`) |
| Branch | `main` (or the branch to deploy) |
| **Root Directory** | leave empty / `.` — this is the build context, **not** `SRC/UserManagement.Api` |
| **Dockerfile Path** | `SRC/UserManagement.Api/Dockerfile` (relative to repository root, uppercase `SRC`) |
| Build Command | *(empty — Dockerfile builds it)* |
| Start Command | *(empty — Dockerfile ENTRYPOINT runs `dotnet UserManagement.Api.dll`)* |
| Instance / plan | as required; the Dockerfile listens on port `5001` |
| Health Check Path | `/health/ready` |

Environment variables (examples; set real values in Render, never in source):

| Key | Notes |
|---|---|
| `MONGODB_URI` | MongoDB connection string, preferably with credentials and `replicaSet` |
| `Auth__JwtSigningKey` | ≥32 random characters |
| `Auth__BootstrapAdminUsername`, `Auth__BootstrapAdminPassword` | bootstrap admin credentials |
| `Cors__AllowedOrigins__0` | exact Web origin, e.g. `https://<web-service>.onrender.com` |
| `Ocr__Enabled`, `Ocr__BaseUrl` | point to the internal OCR service URL |
| `Cloudinary__CloudName`, `Cloudinary__ApiKey`, `Cloudinary__ApiSecret` | or use the local storage path if configured |
| `ASPNETC_URLS` or `ASPNETCORE_URLS` | `http://0.0.0.0:5001` if the platform does not set it |
| `PORT` | if Render requires it, set `5001` to match `EXPOSE`/Dockerfile |

### Web service

| Dashboard field | Value |
|---|---|
| Environment | Docker |
| Build / Image source | Repository (connect `KhoiOK/thuctap`) |
| Branch | `main` (or the branch to deploy) |
| **Root Directory** | leave empty / `.` — **not** `SRC/UserManagement.Web` |
| **Dockerfile Path** | `SRC/UserManagement.Web/Dockerfile` |
| Build Command | *(empty)* |
| Start Command | *(empty — Dockerfile ENTRYPOINT runs `dotnet UserManagement.Web.dll`)* |
| Instance / plan | as required; the Dockerfile listens on port `10000` |
| Health Check Path | `/health/live` |

Environment variables:

| Key | Notes |
|---|---|
| `Api__BaseUrl` | the **actual API service URL** (internal Render URL or public HTTPS URL). The committed default in `appsettings.json` points at an external deployment and must be overridden. |
| `ASPNETCORE_URLS` | `http://0.0.0.0:10000` if needed |

### OCR service

| Dashboard field | Value |
|---|---|
| Environment | Docker |
| Root Directory | `services/paddleocr` (this is the only service whose context is a subfolder) |
| Dockerfile Path | `Dockerfile` (relative to Root Directory) |
| Health Check Path | `/health/ready` |

Keep OCR unreachable from the public internet except through the API; Render's internal service URL is preferred for `Ocr__BaseUrl`.

## Common failure signatures

| Error | Cause | Fix |
|---|---|---|
| `/SRC/UserManagement.Api: not found` | Build context was `SRC/UserManagement.Api` instead of repository root | Set Root Directory to `.` |
| `/SRC/UserManagement.Web: not found` | Build context was `SRC/UserManagement.Web` instead of repository root | Set Root Directory to `.` |
| `MSB3202` / project file not found | Used `src/...` lowercase on Linux | Use `SRC/...` exactly |
| `NETSDK1004: obj/project.assets.json not found` | Restore artifacts not carried into publish stage | Ensure the Dockerfile copies `/src/SRC/<project>/obj` from the `restore` stage (already applied) |
| `Api:BaseUrl` points to another deployment | Render env var missing | Set `Api__BaseUrl` in the Web service |

## Pre-build verification (CI also performs this)

```powershell
# Verify case-sensitive paths from the repository root
Test-Path SRC/UserManagement.Api/Dockerfile
Test-Path SRC/UserManagement.Web/Dockerfile
Test-Path UserManagement.slnx
docker compose config
```
