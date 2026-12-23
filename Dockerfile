FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY .artifacts/api/ ./
USER $APP_UID
EXPOSE 5080
ENTRYPOINT ["dotnet", "TradeFlow.Api.dll"]
