FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /work
COPY global.json Directory.*.props ./
COPY src src
RUN for p in Api Worker ProviderSimulator; do dotnet restore src/PayFlow.$p --locked-mode && dotnet publish src/PayFlow.$p -c Release --no-restore -o /out/$p || exit 1; done
FROM mcr.microsoft.com/dotnet/aspnet:10.0
COPY --from=build /out /app
USER app
WORKDIR /app/Api
ENTRYPOINT ["dotnet"]
