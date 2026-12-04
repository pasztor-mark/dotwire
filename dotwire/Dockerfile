FROM mcr.microsoft.com/dotnet/sdk:10.0-resolute@sha256:d203e2986fa0c251d9b8b67d2b8863e1305ed2f5609b79c9fa7c5e9191b9b990 AS build
RUN apt-get update \
    && apt-get install -y --no-install-recommends clang zlib1g-dev \
    && rm -rf /var/lib/apt/lists/*
ARG BUILD_CONFIGURATION=Release
WORKDIR /src
COPY ["dotwire/dotwire.csproj", "dotwire/"]
RUN dotnet restore "dotwire/dotwire.csproj"
COPY . .
WORKDIR "/src/dotwire"
RUN dotnet publish "./dotwire.csproj" -c $BUILD_CONFIGURATION -o /app/publish

FROM mcr.microsoft.com/dotnet/runtime-deps:10.0-resolute@sha256:fa1bf193c81a06f36ed052f267a4c278030c08d06524178654ee5fc5cf9132a7 AS final
LABEL org.opencontainers.image.source="https://github.com/pasztor-mark/dotwire" \
      org.opencontainers.image.licenses="Apache-2.0"
COPY dotwire/pq-openssl.cnf /etc/dotwire/pq-openssl.cnf
ENV OPENSSL_CONF=/etc/dotwire/pq-openssl.cnf \
    ASPNETCORE_URLS="http://127.0.0.1:8080;https://+:8443"
USER $APP_UID
WORKDIR /app
EXPOSE 8443
COPY --from=build /app/publish/dotwire ./dotwire
HEALTHCHECK --interval=10s --timeout=3s --retries=5 CMD ["/app/dotwire", "--healthcheck"]
ENTRYPOINT ["./dotwire"]
