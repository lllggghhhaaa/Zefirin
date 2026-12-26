# docker build -t zefirin .
FROM mcr.microsoft.com/dotnet/sdk:11.0 AS build
WORKDIR /source
COPY Directory.Build.props Zefirin.slnx LICENSE THIRD-PARTY-NOTICES.txt ./
COPY src/ src/
RUN dotnet publish src/Zefirin.Server -c Release -o /server

FROM mcr.microsoft.com/dotnet/aspnet:11.0
WORKDIR /app
COPY --from=build /server .
# One folder per physical drive. Set Zefirin__Drives__1 and so on for more.
ENV ASPNETCORE_HTTP_PORTS=8080 Zefirin__Drives__0=/data/drive1
EXPOSE 8080
RUN mkdir -p /data/drive1 && chown -R app:app /data
VOLUME /data/drive1
USER app
ENTRYPOINT ["dotnet", "Zefirin.Server.dll"]
