FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
ARG PROJECT=K2
WORKDIR /app
COPY Directory.Build.props .
COPY src/ src/
COPY ui/ ui/
RUN dotnet publish src/${PROJECT}/${PROJECT}.csproj -c Release -o /out

FROM mcr.microsoft.com/dotnet/aspnet:10.0-noble
ARG PROJECT=K2
WORKDIR /app
RUN apt-get update && apt-get install --no-install-recommends -y libldap2 libsqlite3-0 && rm -rf /var/lib/apt/lists/*
COPY --from=build /out/ ./
RUN install -d -m 0700 -o "$APP_UID" /app/state /app/data
ENV ASPNETCORE_URLS=http://+:8080
ENV APPLICATION=${PROJECT}
USER $APP_UID
EXPOSE 8080
ENTRYPOINT ["sh","-c","exec dotnet \"$APPLICATION.dll\" \"$@\"","app"]
