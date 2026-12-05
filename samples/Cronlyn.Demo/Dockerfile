# The Cronlyn demo as a container image, built from this repository's source.
#
#   docker build -f samples/Cronlyn.Demo/Dockerfile -t cronlyn-demo .     (build context: the repository root)
#   docker run --rm -p 127.0.0.1:8080:8080 cronlyn-demo                   then open http://localhost:8080/
#
# FOR YOUR OWN MACHINE ONLY. The image sets Demo__TrustNonLocalVisitors=true: anyone who can reach the port is signed in as
# demo-operator and the MCP demo token works from any address, so they can retry, trigger and delete jobs. Never publish the
# port on a host others can reach. SQLite lives in /tmp: the demo starts from scratch on every run.
# Multi-arch (linux/amd64, linux/arm64): the SDK stage runs on the build machine and cross-publishes, so no emulation is needed.

FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:11.0-resolute AS build
ARG TARGETARCH
WORKDIR /repo
# Only what the demo's build reads (see Dockerfile.dockerignore): the shared props, .editorconfig (analyzers are errors), brand/, src/ and the demo.
COPY . .
# sharing=locked: the amd64 and arm64 builds both run on the build machine and would otherwise restore into the same cache at once.
RUN --mount=type=cache,id=cronlyn-nuget,target=/root/.nuget/packages,sharing=locked \
    dotnet publish samples/Cronlyn.Demo/Cronlyn.Demo.csproj -c Release -a "$TARGETARCH" --no-self-contained -o /app

# Chiseled: no shell, no package manager, non-root user "app" (UID 1654), port 8080 by default. The "extra" variant adds the ICU
# and tzdata the demo needs (cron schedules in Europe/Brussels); SQLite's native library ships with the app.
FROM mcr.microsoft.com/dotnet/aspnet:11.0-resolute-chiseled-extra
WORKDIR /app
COPY --from=build /app .
# DataProtection: the keys live and die with the container, like the demo's data; no need to warn about it.
ENV ASPNETCORE_HTTP_PORTS=8080 \
    ConnectionStrings__sqlite="Data Source=/tmp/cronlyn-demo.db" \
    Demo__TrustNonLocalVisitors=true \
    Logging__LogLevel__Microsoft.AspNetCore.DataProtection=Error
EXPOSE 8080
USER $APP_UID
# No HEALTHCHECK: the chiseled image has no shell or curl to run one. The app answers GET /health with "Healthy".
LABEL org.opencontainers.image.title="Cronlyn demo" \
      org.opencontainers.image.description="The Cronlyn demo app: every feature of the .NET job scheduler, its dashboard and its MCP server. Local use only." \
      org.opencontainers.image.source="https://github.com/Atypical-Consulting/Cronlyn" \
      org.opencontainers.image.licenses="MIT"
ENTRYPOINT ["dotnet", "Cronlyn.Demo.dll"]
