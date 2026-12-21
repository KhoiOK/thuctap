# Docker Build Fix Report

**Date:** 2026-12-21
**Scope:** Docker Desktop and Render build failures `/SRC/UserManagement.Api: not found` and `/SRC/UserManagement.Web: not found`.

## Root cause

There were **two independent problems**, both visible only with a repository-root build context:

1. **Missing root `.dockerignore` / context confusion.** The API and Web Dockerfiles use `COPY SRC/...` and must be built with `context: .` (repository root). Docker uses `.dockerignore` **only at the context root**; the per-project `.dockerignore` files under `SRC/UserManagement.*/` are ignored when the context is the repository root. With no root `.dockerignore`, local `bin/`, `obj/`, secrets and logs were sent in the context, and a wrong Root Directory on Render (for example `SRC/UserManagement.Api`) immediately produced `/SRC/UserManagement.Api: not found`.

2. **Restore artifacts were discarded between stages.** Both Dockerfiles restored in a `restore` stage and published with `--no-restore` in a `build` stage, but copied only `/root/.nuget/packages` forward. `dotnet publish --no-restore` still requires `obj/project.assets.json`; with a correct root `.dockerignore` excluding `**/obj/`, restore output is not in the build context, so the first real build failed with `NETSDK1004: Assets file '/src/SRC/UserManagement.Api/obj/project.assets.json' not found`.

The directory name is `SRC/` (uppercase) on disk and in `UserManagement.slnx`. This was verified on the local filesystem; a lowercase `src/` in a Render/Docker setting also produces "not found" on Linux.

## Files changed

| File | Change |
|---|---|
| `.dockerignore` | **Added** root-level ignore file. Keeps `SRC/`, `services/`, `UserManagement.slnx` in context; excludes `**/bin/`, `**/obj/`, `**/TestResults/`, local secrets, `.env`, logs, OCR caches. |
| `SRC/UserManagement.Api/Dockerfile` | Copy `obj/` from the `restore` stage into the `build` stage so `dotnet publish --no-restore` can find `project.assets.json`. No `COPY` paths/source layout changed. |
| `SRC/UserManagement.Web/Dockerfile` | Same restore-artifact copy for the Web project. |
| `.github/workflows/ci.yml` | Added a case-sensitive pre-build check for `UserManagement.slnx`, both project files, both Dockerfiles and the OCR Dockerfile before the Docker matrix builds. |
| `docs/DOCKER_DEPLOYMENT.md` | **Added** local build commands and exact Render Dashboard fields (Root Directory, Dockerfile Path, env vars, health checks). |

`docker-compose.yml` already had the correct repository-root contexts; no Compose change was necessary.

## Build context before and after

| Item | Before | After |
|---|---|---|
| API Compose context | `context: .` | unchanged — repository root |
| Web Compose context | `context: .` | unchanged — repository root |
| OCR Compose context | `context: ./services/paddleocr` | unchanged |
| CI Docker context | `context: .` for all three images | unchanged; source precheck added |
| Root `.dockerignore` | missing | present, does not ignore `SRC/` |
| Render Root Directory (documented) | was not documented; wrong value causes the reported error | `.` / empty for API and Web; `services/paddleocr` for OCR |
| API Dockerfile path | `SRC/UserManagement.Api/Dockerfile` | unchanged, verified case |
| Web Dockerfile path | `SRC/UserManagement.Web/Dockerfile` | unchanged, verified case |

## Verification performed

Docker daemon was available (`Docker Engine 29.10.2`, Desktop `desktop-linux` driver). Commands were run from the repository root:

| Command | Result |
|---|---|
| `docker compose config --quiet` | **Passed** (exit 0). Resolved contexts: API and Web = repository root; OCR = `services/paddleocr`. |
| `docker build -f SRC/UserManagement.Api/Dockerfile -t user-management-api .` | **Passed after fix.** First attempt failed with `NETSDK1004`; after carrying `obj/` into the publish stage, build succeeded. Image `user-management-api:latest`, ID `c9caf089a1a0`, 384 MB. |
| `docker build -f SRC/UserManagement.Web/Dockerfile -t user-management-web .` | **Passed after fix.** Image `user-management-web:latest`, ID `277e5a8bf75d`, 353 MB. |
| Path check | `SRC/UserManagement.Api`, `SRC/UserManagement.Web`, both Dockerfiles, both `.csproj` files, `UserManagement.slnx`, Compose and OCR Dockerfile all exist with exact case. |

No build was claimed successful before it actually passed. The API's first failed build is recorded above because it revealed the second root cause.

## Render configuration (Dashboard, no unsupported YAML)

No `render.yaml` was found in the repository, and none was created. Set the following in the Render Dashboard:

- **API service:** Root Directory empty/`.`; Dockerfile Path `SRC/UserManagement.Api/Dockerfile`; no custom build/start command; Health Check `/health/ready`; env vars as listed in `docs/DOCKER_DEPLOYMENT.md`.
- **Web service:** Root Directory empty/`.`; Dockerfile Path `SRC/UserManagement.Web/Dockerfile`; no custom build/start command; Health Check `/health/live`; set `Api__BaseUrl` to the real API service URL.
- **OCR service:** Root Directory `services/paddleocr`; Dockerfile Path `Dockerfile`; Health Check `/health/ready`.

The most likely Render-side cause of the reported error is a Root Directory set to `SRC/UserManagement.Api` or `SRC/UserManagement.Web`. It must be the repository root for API and Web.

## Unverified items

- A Render deployment was **not** triggered from this machine; the Dashboard values are derived from the verified local Docker behavior and the Dockerfile paths, not from a live Render build.
- Docker Compose was only config-validated; the full stack (`docker compose up`) was not started, so runtime health of MongoDB/OCR/Web together is not verified here.
- The GitHub Actions change was not run on GitHub; the shell precheck is straightforward but CI execution is unverified.
- The local environment contains `.env` and `appsettings.Development.local.json` with secrets; these are gitignored and excluded by the root `.dockerignore`. They were not modified.
