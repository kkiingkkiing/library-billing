FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY Library.Billing/Library.Billing.csproj Library.Billing/
RUN dotnet restore Library.Billing/Library.Billing.csproj
COPY Library.Billing/ Library.Billing/
RUN dotnet publish Library.Billing -c Release --no-restore -o /out

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /out/ ./
RUN mkdir -p /data && chown app:app /data
USER app
ENV ASPNETCORE_HTTP_PORTS=8080 BillingDatabase=/data/billing.db
EXPOSE 8080
ENTRYPOINT ["dotnet", "Library.Billing.dll"]
