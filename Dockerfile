ARG BUILDPLATFORM
FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0.405-noble@sha256:75e4e163eab3277548a21815b44d3ac4aef3ecfd86150ab7543ba9074555dc2e AS parquet-net10-build
ARG TARGETARCH
LABEL org.opencontainers.image.title="parquet-net10-build"
WORKDIR /build
COPY nuget.config global.json Directory.*.props .editorconfig ./
COPY src/ParquetService/*.csproj src/ParquetService/packages.lock.json src/ParquetService/
ENV NUGET_ENABLE_ENHANCED_HTTP_RETRY=true NUGET_ENHANCED_MAX_NETWORK_TRY_COUNT=10 NUGET_ENHANCED_NETWORK_RETRY_DELAY_MILLISECONDS=3000
RUN dotnet restore src/ParquetService -a $TARGETARCH --locked-mode && dotnet nuget locals http-cache --clear
COPY src/ src/
COPY migrations/ migrations/
RUN dotnet publish src/ParquetService -a $TARGETARCH --no-restore -c Release -o /app && mkdir /scratch

FROM mcr.microsoft.com/dotnet/aspnet:10.0.16-noble@sha256:48d998547a4ababd526e52f9d11420393ca8671648025978813ec7f46feae8b4
WORKDIR /app
COPY --from=parquet-net10-build /app/ ./
COPY --from=parquet-net10-build --chown=10001:10001 /scratch/ /scratch/
ENV ASPNETCORE_HTTP_PORTS="" PATH="/app:$PATH"
EXPOSE 8000
USER 10001:10001
ENTRYPOINT ["/app/parquet-service"]
