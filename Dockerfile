FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
ARG PROJECT
WORKDIR /repo
COPY . .
RUN dotnet publish "src/$PROJECT" -c Release -o /app

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /app .
USER $APP_UID
# compose.yaml says which program. There is no shell, because it drops variables with a hyphen in the name.
ENTRYPOINT ["dotnet"]
