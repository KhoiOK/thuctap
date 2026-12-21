# syntax=docker/dockerfile:1
#
# The API image.
#
# The image is built for a CPU-only Linux server, so:
#   - the publish is done for a single RID (linux-x64). Without it the SDK
#     copies EVERY native runtime of every referenced package into the output -
#     for SkiaSharp alone that is ~190 MB of Windows, macOS and Linux binaries,
#     of which the container needs exactly one 12 MB file.
#   - the publish is --self-contained false, so the runtime comes from the
#     aspnet base image and is not duplicated in the layer.
#   - the NuGet restore is a separate layer, so a change in the source code
#     does not re-download the packages.
#   - the image runs as a NON-ROOT user, so a container escape does not give
#     the attacker the root of the host.
#
# Build from the REPOSITORY ROOT (the context must contain the whole solution,
# because the project references the other projects):
#   docker build -f SRC/UserManagement.Api/Dockerfile -t user-management-api .
#
# Run:
#   docker run -p 5001:5001 \
#     -e MONGODB_URI="mongodb://mongo:27017/?replicaSet=rs0" \
#     -e Auth__JwtSigningKey="$(openssl rand -base64 48)" \
#     user-management-api

# ---------------------------------------------------------------------------
# Stage 1 - the restore.
#
# Only the project files are copied, so the layer is invalidated by a change of
# a dependency and NOT by a change of a source file.
# ---------------------------------------------------------------------------
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS restore
WORKDIR /src

# The two project files of the API and of the Web project. The Web project is
# needed because the solution is restored as a whole: a reference that is not
# restorable breaks the restore of everything.
COPY SRC/UserManagement.Api/UserManagement.Api.csproj SRC/UserManagement.Api/
COPY SRC/UserManagement.Web/UserManagement.Web.csproj SRC/UserManagement.Web/

# A fake placeholder makes the restore work without the source files. The
# sources are copied in the next stage and the restore is repeated with the
# real files - the packages are already in the cache, so it is fast.
RUN mkdir -p SRC/UserManagement.Api SRC/UserManagement.Web \
    && touch SRC/UserManagement.Api/Placeholder.cs \
             SRC/UserManagement.Web/Placeholder.cs \
    && dotnet restore SRC/UserManagement.Api/UserManagement.Api.csproj \
        --runtime linux-x64 \
    && rm -rf SRC/UserManagement.Api/Placeholder.cs SRC/UserManagement.Web/Placeholder.cs

# ---------------------------------------------------------------------------
# Stage 2 - the publish.
# ---------------------------------------------------------------------------
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

# The packages AND the generated assets (obj/project.assets.json, nuget.g.props,
# ...) are restored in the previous stage. Only copying ~/.nuget/packages is not
# enough: --no-restore in the publish stage still needs the assets file, and a
# root .dockerignore correctly excludes obj/ from the build context.
COPY --from=restore /root/.nuget/packages /root/.nuget/packages
COPY --from=restore /src/SRC/UserManagement.Api/obj /src/SRC/UserManagement.Api/obj

COPY SRC/UserManagement.Api/ SRC/UserManagement.Api/
COPY SRC/UserManagement.Web/ SRC/UserManagement.Web/

RUN dotnet publish SRC/UserManagement.Api/UserManagement.Api.csproj \
        -c Release \
        -r linux-x64 \
        --self-contained false \
        --no-restore \
        -o /app/publish \
    && rm -rf /root/.nuget/packages /tmp/NuGetScratchroot

# ---------------------------------------------------------------------------
# Stage 3 - the runtime.
#
# It is the ASP.NET runtime image, so the .NET runtime is NOT copied into the
# application layer: the base image already holds it, and a duplicated runtime
# would add ~200 MB for nothing.
# ---------------------------------------------------------------------------
FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app

# The image is non-root. The user is created in the base image already, but the
# explicit UID makes the ownership of the files deterministic.
RUN mkdir -p /app && chown -R app:app /app \
    && apt-get update \
    && apt-get install -y --no-install-recommends curl \
    && rm -rf /var/lib/apt/lists/*

COPY --from=build --chown=app:app /app/publish ./

# The container listens on 5001 by default; the platform overrides it with
# ASPNETCORE_URLS. The URLs are in the ASPNETCORE_* namespace so the
# platform (Render, Kubernetes) can override them with an environment variable.
ENV ASPNETCORE_URLS=http://0.0.0.0:5001 \
    ASPNETCORE_ENVIRONMENT=Production \
    DOTNET_RUNNING_IN_CONTAINER=true \
    DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=false

EXPOSE 5001

# The health check asks the READINESS probe: it answers 503 until MongoDB is
# reachable and the REQUIRED indexes exist, so the container is only reported
# as healthy once it can actually serve traffic. The liveness probe
# (/health/live) would report a container as healthy while its indexes are
# still missing.
#
# The start period covers the index creation on the first boot.
HEALTHCHECK --interval=30s --timeout=10s --start-period=60s --retries=3 \
    CMD curl -fsS "http://localhost:5001/health/ready" || exit 1

# The container runs as the non-root "app" user that the base image provides.
USER app

ENTRYPOINT ["dotnet", "UserManagement.Api.dll"]
