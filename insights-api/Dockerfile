# syntax=docker/dockerfile:1
# Multi-stage build: SDK image compiles, small runtime image runs. Built once by GitHub Actions,
# signed, pushed to ECR and deployed by Argo CD to every tenant namespace (same image everywhere).

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY Directory.Build.props .editorconfig ./
COPY src/ src/
RUN dotnet restore src/RetailMedia.Insights.Api/RetailMedia.Insights.Api.csproj
RUN dotnet publish src/RetailMedia.Insights.Api/RetailMedia.Insights.Api.csproj -c Release -o /app --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app

ENV ASPNETCORE_HTTP_PORTS=8080 \
    DOTNET_gcServer=1
COPY --from=build /app .
USER app
EXPOSE 8080
ENTRYPOINT ["dotnet", "RetailMedia.Insights.Api.dll"]
