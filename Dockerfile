# docker build -t zefirin .
# Builds on this machine's processor for the one the image is for.
FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:11.0 AS build
ARG TARGETARCH
WORKDIR /source
COPY Directory.Build.props Zefirin.slnx LICENSE THIRD-PARTY-NOTICES.txt ./
COPY src/ src/
RUN dotnet publish src/Zefirin.Server -c Release -a $TARGETARCH --self-contained false -o /server && mkdir -p /data/drive1

FROM mcr.microsoft.com/dotnet/aspnet:11.0
WORKDIR /app
LABEL org.opencontainers.image.source=https://github.com/lllggghhhaaa/Zefirin org.opencontainers.image.licenses=Apache-2.0
COPY --from=build /server .
COPY --from=build --chown=app:app /data /data
# One folder per physical drive. Set Zefirin__Drives__1 and so on for more.
ENV ASPNETCORE_HTTP_PORTS=8080 Zefirin__Drives__0=/data/drive1
EXPOSE 8080
VOLUME /data/drive1
USER app
ENTRYPOINT ["dotnet", "Zefirin.Server.dll"]
