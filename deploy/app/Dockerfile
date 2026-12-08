# syntax=docker/dockerfile:1
#
# The two deployed TimeSloth processes, built from the repository root:
#
#   docker build -f deploy/app/Dockerfile --target app    -t timesloth-app    .
#   docker build -f deploy/app/Dockerfile --target worker -t timesloth-worker .
#
# deploy/app/build-images.ps1 drives both and passes the SPA settings.
#
#   app     the API and the built SPA on one origin (wwwroot, SpaHostingSetup)
#   worker  the signal sweep (TimeSloth.SignalWorker)
#
# Neither image holds configuration or secrets: everything arrives as environment
# variables of the container (deploy/app/README.txt lists them).

# -- SPA -----------------------------------------------------------------------
FROM node:24-alpine AS spa
WORKDIR /spa

COPY src/frontend/package.json src/frontend/package-lock.json ./
RUN npm ci --no-audit --no-fund

COPY src/frontend/ ./

# The OIDC settings are compiled into the bundle (Vite inlines VITE_*). None is a
# secret: a SPA is a public client. They come from provision-identity's spa.env.
ARG VITE_OIDC_AUTHORITY
ARG VITE_OIDC_CLIENT_ID
ARG VITE_OIDC_REDIRECT_URI
ARG VITE_OIDC_SILENT_REDIRECT_URI
ARG VITE_OIDC_POST_LOGOUT_REDIRECT_URI
ARG VITE_OIDC_PROJECT_SCOPE
RUN test -n "$VITE_OIDC_AUTHORITY" && test -n "$VITE_OIDC_CLIENT_ID" && test -n "$VITE_OIDC_PROJECT_SCOPE" \
    || (echo "VITE_OIDC_* build arguments are missing: without them the SPA falls back to FakeAuth." >&2; exit 1)
RUN npm run build

# -- .NET ------------------------------------------------------------------------
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS dotnet
WORKDIR /src

# global.json is deliberately not copied: it pins the workstation's SDK feature
# band, and the image's SDK is whatever the 10.0 tag carries. The target framework
# is what matters, and Directory.Build.props carries it.
COPY Directory.Build.props Directory.Packages.props ./
COPY src/ src/

RUN dotnet publish src/TimeSloth.Hosting/TimeSloth.Hosting.csproj -c Release -o /out/app --nologo \
 && dotnet publish src/TimeSloth.SignalWorker/TimeSloth.SignalWorker.csproj -c Release -o /out/worker --nologo

# -- app -------------------------------------------------------------------------
FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS app
WORKDIR /app
COPY --from=dotnet /out/app ./
COPY --from=spa /spa/dist ./wwwroot
ENV ASPNETCORE_HTTP_PORTS=8080 \
    ASPNETCORE_ENVIRONMENT=Production
EXPOSE 8080
USER $APP_UID
ENTRYPOINT ["dotnet", "TimeSloth.Hosting.dll"]

# -- worker ----------------------------------------------------------------------
# aspnet, not runtime: the worker shares the Services/ServiceDefaults graph, which
# references the ASP.NET Core shared framework.
FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS worker
WORKDIR /app
COPY --from=dotnet /out/worker ./
# The probe listener (ProbeListener) answers here; a Serverless Container also
# sets PORT itself, which wins.
ENV DOTNET_ENVIRONMENT=Production \
    PORT=8080
EXPOSE 8080
USER $APP_UID
ENTRYPOINT ["dotnet", "TimeSloth.SignalWorker.dll"]
