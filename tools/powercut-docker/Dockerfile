FROM mcr.microsoft.com/dotnet/sdk:10.0

RUN apt-get update \
    && apt-get install -y --no-install-recommends dmsetup e2fsprogs util-linux xfsprogs \
    && rm -rf /var/lib/apt/lists/*

WORKDIR /src
COPY . .
RUN dotnet restore tools/SatsaviDB.MultiProcessProbe/SatsaviDB.MultiProcessProbe.csproj \
    && dotnet publish tools/SatsaviDB.MultiProcessProbe/SatsaviDB.MultiProcessProbe.csproj \
        -c Release --no-restore -o /opt/satsavi-probe

RUN chmod +x /src/tools/powercut-docker/run-ext4-device-loss.sh
ENTRYPOINT ["/src/tools/powercut-docker/run-ext4-device-loss.sh"]
