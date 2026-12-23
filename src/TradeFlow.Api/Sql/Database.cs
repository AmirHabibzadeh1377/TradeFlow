using Microsoft.Data.SqlClient;

namespace TradeFlow.Api;

internal static class Database
{
    internal const string Local = @"Server=(localdb)\MSSQLLocalDB;Database=TradeFlow;Integrated Security=true;Encrypt=false";

    internal static string Script(string name)
    {
        using StreamReader reader = new(typeof(Database).Assembly
            .GetManifestResourceStream($"TradeFlow.Api.Sql.{name}.sql")!);
        return reader.ReadToEnd();
    }

    internal static void Migrate(string settings)
    {
        SqlConnectionStringBuilder config = new(settings);
        if (string.IsNullOrWhiteSpace(config.InitialCatalog) ||
            new[] { "master", "tempdb", "msdb", "model" }.Contains(config.InitialCatalog, StringComparer.OrdinalIgnoreCase))
            throw new InvalidOperationException("Specify a dedicated TradeFlow database.");
        if (settings == Local)
        {
            config.InitialCatalog = "master";
            using SqlConnection master = new(config.ConnectionString);
            master.Open();
            using SqlCommand create = new("IF DB_ID('TradeFlow') IS NULL EXEC('CREATE DATABASE [TradeFlow]')", master);
            create.ExecuteNonQuery();
        }
        using SqlConnection connection = new(settings);
        connection.Open();
        using SqlTransaction tx = connection.BeginTransaction();
        using SqlCommand migration = new(Script("001"), connection, tx);
        migration.ExecuteNonQuery();
        tx.Commit();
    }
}
