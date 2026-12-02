# The API image.
#
# The publish is done for a single RID (linux-x64). Without it the SDK copies
# EVERY native runtime of every referenced package into the output - for SkiaSharp
# alone that is ~190 MB of Windows, macOS and Linux binaries, of which the
# container needs exactly one 12 MB file. The RID also places libSkiaSharp.so
# next to the application, which is where the runtime looks for it.

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY *.csproj ./
RUN dotnet restore
COPY . .
RUN dotnet publish -c Release -r linux-x64 --self-contained false -o /app/publish

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /app/publish .
ENV ASPNETCORE_URLS=http://0.0.0.0:10000
EXPOSE 10000
ENTRYPOINT ["dotnet", "UserManagement.Api.dll"]
