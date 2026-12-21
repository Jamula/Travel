FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0 AS build
ARG TARGETARCH
WORKDIR /src
COPY Directory.Build.props ./
COPY src/Travel.Api/Travel.Api.csproj src/Travel.Api/
RUN dotnet restore src/Travel.Api/Travel.Api.csproj
COPY src/Travel.Api/ src/Travel.Api/
RUN if [ "$TARGETARCH" = "amd64" ]; then RID=linux-x64; else RID=linux-$TARGETARCH; fi; \
    dotnet publish src/Travel.Api/Travel.Api.csproj -c Release -r "$RID" --self-contained false -o /app

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /app .
ENV ASPNETCORE_URLS=http://0.0.0.0:8080
ENV ASPNETCORE_ENVIRONMENT=Production
EXPOSE 8080
USER $APP_UID
ENTRYPOINT ["dotnet", "Travel.Api.dll"]
