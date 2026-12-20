FROM mcr.microsoft.com/dotnet/sdk:10.0@sha256:75e4e163eab3277548a21815b44d3ac4aef3ecfd86150ab7543ba9074555dc2e AS build
WORKDIR /source
ENV DOTNET_CLI_TELEMETRY_OPTOUT=1
COPY AgentModelIntegrator.csproj ./
RUN --network=none dotnet restore --source /source
COPY Program.cs appsettings.json ./
COPY Api/*.cs Api/
COPY Clients/*.cs Clients/
COPY Codex/*.cs Codex/
COPY Configuration/*.cs Configuration/
COPY Controllers/*.cs Controllers/
COPY Dto/*.cs Dto/
COPY Exceptions/*.cs Exceptions/
COPY Mappers/*.cs Mappers/
COPY Serialization/*.cs Serialization/
COPY Services/*.cs Services/
COPY Streaming/*.cs Streaming/
RUN --network=none dotnet publish -c Release --no-restore -o /publish \
    && install -d -m 0770 -o 65532 -g 65532 /state/ami

FROM build AS checks
COPY tests/Ami.Tests.csproj tests/FailingWriteStream.cs tests/SingleByteStream.cs tests/StartedResponseFeature.cs tests/UnitTests.cs tests/
RUN --network=none dotnet restore tests/Ami.Tests.csproj --source /source \
    && dotnet run --project tests/Ami.Tests.csproj -c Release --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0-azurelinux3.0-distroless-extra@sha256:5efca42a75c78c16876e36912483be9152f5b26948a83500c364a2a0c9d61b04
LABEL org.opencontainers.image.title="Agent Model Integrator" org.opencontainers.image.version="0.1.5-dev"
WORKDIR /app
COPY --from=build --chmod=0444 /publish/ami.dll /publish/ami.deps.json /publish/ami.runtimeconfig.json /publish/appsettings.json ./
COPY --from=build --chmod=0555 /publish/ami /app/ami
# переносим сам подкаталог с его группой и правами, а не только содержимое пустой папки
COPY --from=build /state/ /var/lib/
ENV PATH="/app:${PATH}" DOTNET_EnableDiagnostics=0 ASPNETCORE_HTTP_PORTS=""
USER 65532:65532
ENTRYPOINT ["ami"]
CMD ["serve"]
