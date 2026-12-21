# syntax=docker/dockerfile:1
#
# The Web image.
#
# The image is built for a CPU-only Linux server, so:
#   - the publish is done for a single RID (linux-x64). Without it the SDK
#     copies EVERY native runtime of every referenced package into the output -
#     for SkiaSharp alone that is ~190 MB of Windows, macOS and Linux binaries,
#     of which the container needs exactly one 12 MB file. The RID also places
#     libSkiaSharp.so next to the application, which is where the runtime
#     looks for it.
#   - the publish is --self-contained false, so the runtime comes from the
#     aspnet base image and is not duplicated in the layer.
#   - the image runs as a NON-ROOT user.
#
# Build from the REPOSITORY ROOT (the context must contain the whole solution):
#   docker build -f SRC/UserManagement.Web/Dockerfile -t user-management-web .
#
# Run:
#   docker run -p 10000:10000 \
#     -e Api__BaseUrl="http://user-management-api:5001" \
#     user-management-web

# ---------------------------------------------------------------------------
# Stage 1 - the restore.
#
# Only the project files are copied, so the layer is invalidated by a change of
# a dependency and NOT by a change of a source file.
# ---------------------------------------------------------------------------
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS restore
WORKDIR /src

COPY SRC/UserManagement.Web/UserManagement.Web.csproj SRC/UserManagement.Web/
COPY SRC/UserManagement.Api/UserManagement.Api.csproj SRC/UserManagement.Api/

RUN mkdir -p SRC/UserManagement.Web SRC/UserManagement.Api \
    && touch SRC/UserManagement.Web/Placeholder.cs \
             SRC/UserManagement.Api/Placeholder.cs \
    && dotnet restore SRC/UserManagement.Web/UserManagement.Web.csproj \
        --runtime linux-x64 \
    && rm -rf SRC/UserManagement.Web/Placeholder.cs SRC/UserManagement.Api/Placeholder.cs

# ---------------------------------------------------------------------------
# Stage 2 - the publish.
# ---------------------------------------------------------------------------
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

COPY --from=restore /root/.nuget/packages /root/.nuget/packages
COPY --from=restore /src/SRC/UserManagement.Web/obj /src/SRC/UserManagement.Web/obj

COPY SRC/UserManagement.Web/ SRC/UserManagement.Web/
COPY SRC/UserManagement.Api/ SRC/UserManagement.Api/

RUN dotnet publish SRC/UserManagement.Web/UserManagement.Web.csproj \
        -c Release \
        -r linux-x64 \
        --self-contained false \
        --no-restore \
        -o /app/publish \
    && rm -rf /root/.nuget/packages /tmp/NuGetScratchroot

# ---------------------------------------------------------------------------
# Stage 3 - the runtime.
# ---------------------------------------------------------------------------
FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app

RUN mkdir -p /app && chown -R app:app /app \
    && apt-get update \
    && apt-get install -y --no-install-recommends curl \
    && rm -rf /var/lib/apt/lists/*

COPY --from=build --chown=app:app /app/publish ./

ENV ASPNETCORE_URLS=http://0.0.0.0:10000 \
    ASPNETCORE_ENVIRONMENT=Production \
    DOTNET_RUNNING_IN_CONTAINER=true

EXPOSE 10000

# The health check asks the liveness probe: the Web tier is stateless, so it is
# ready as soon as the process answers. A failure of the API is a DEGRADED
# tier, not a dead one - the Web app still renders the pages and shows the
# error, so restarting the container would not help.
HEALTHCHECK --interval=30s --timeout=10s --start-period=30s --retries=3 \
    CMD curl -fsS "http://localhost:10000/health/live" || exit 1

USER app

ENTRYPOINT ["dotnet", "UserManagement.Web.dll"]
