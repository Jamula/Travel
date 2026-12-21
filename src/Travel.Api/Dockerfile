FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0 AS build
ARG TARGETARCH
WORKDIR /source
COPY Directory.Build.props ./
COPY src/Travel.Api/Travel.Api.csproj src/Travel.Api/
RUN dotnet restore src/Travel.Api/Travel.Api.csproj
COPY src/Travel.Api/ src/Travel.Api/
RUN if [ "$TARGETARCH" = "amd64" ]; then RID=linux-x64; else RID=linux-$TARGETARCH; fi; \
    dotnet publish src/Travel.Api/Travel.Api.csproj -c Release -r "$RID" --self-contained false -o /app

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app
COPY --from=build /app ./
USER $APP_UID
EXPOSE 8080
ENV ASPNETCORE_HTTP_PORTS=8080
ENTRYPOINT ["dotnet", "Travel.Api.dll"]
