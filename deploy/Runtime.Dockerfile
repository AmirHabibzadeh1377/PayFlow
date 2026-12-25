FROM mcr.microsoft.com/dotnet/aspnet:10.0
COPY . /app
USER app
WORKDIR /app/Api
ENTRYPOINT ["dotnet"]
