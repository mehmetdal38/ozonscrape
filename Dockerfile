FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY Probe.csproj .
RUN dotnet restore
COPY Program.cs .
RUN dotnet publish -c Release -o /out --no-restore
FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /out .
ENV ASPNETCORE_HTTP_PORTS=8080
EXPOSE 8080
# Prepare the dedicated volume as root only during startup, then drop privileges.
USER root
RUN command -v setpriv >/dev/null || (apt-get update && apt-get install -y --no-install-recommends util-linux && rm -rf /var/lib/apt/lists/*)
ENTRYPOINT ["/bin/sh", "-c", "set -eu; if [ -n \"$RAILWAY_VOLUME_MOUNT_PATH\" ]; then case \"$RAILWAY_VOLUME_MOUNT_PATH\" in /data) mkdir -p /data/akakce-batch-v1; chown app:app /data /data/akakce-batch-v1; chmod 700 /data /data/akakce-batch-v1;; *) echo 'Unexpected queue volume mount'; exit 1;; esac; fi; exec setpriv --reuid=app --regid=app --clear-groups -- dotnet Probe.dll"]
