FROM node:24 AS ui-build
WORKDIR /src
COPY frontend/package.json frontend/package-lock.json ./
RUN npm ci --no-audit --no-fund
COPY frontend/index.html frontend/vite.config.ts frontend/tsconfig.json ./
COPY frontend/public ./public
COPY frontend/src ./src
RUN npm run build

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS api-build
WORKDIR /src
COPY backend/MyLittleLibrary.Api/MyLittleLibrary.Api.csproj MyLittleLibrary.Api/
RUN dotnet restore MyLittleLibrary.Api/MyLittleLibrary.Api.csproj
COPY backend/MyLittleLibrary.Api MyLittleLibrary.Api/
COPY --from=ui-build /src/dist MyLittleLibrary.Api/wwwroot/
RUN dotnet publish MyLittleLibrary.Api/MyLittleLibrary.Api.csproj -c Release -o /app/publish --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=api-build /app/publish .
EXPOSE 8080
USER $APP_UID
ENTRYPOINT ["dotnet", "MyLittleLibrary.Api.dll"]
