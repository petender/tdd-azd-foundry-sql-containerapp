using System.Data;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Microsoft.Data.SqlClient;

try
{
    await BootstrapAsync();
    return 0;
}
catch (Exception ex)
{
    Console.Error.WriteLine($"SQL bootstrap failed: {ex.Message}");
    return 1;
}

static async Task BootstrapAsync()
{
    string Required(string name) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } value
        ? value : throw new InvalidOperationException($"Missing {name}; see deployment prerequisites.");

    var subscription = Required("AZURE_SUBSCRIPTION_ID");
    var group = Required("AZURE_RESOURCE_GROUP");
    var app = Required("SERVICE_WEB_NAME");
    var server = Required("AZURE_SQL_SERVER_NAME");
    var fqdn = Required("SQL_SERVER");
    var database = Required("SQL_DATABASE");
    var principalId = Guid.Parse(Required("AZURE_CONTAINER_APP_PRINCIPAL_ID"));
    var expectedAdmin = Guid.Parse(Required("AZURE_SQL_ADMIN_OBJECT_ID"));
    var adminIp = Required("AZURE_SQL_ADMIN_IP");
    if (!IPAddress.TryParse(adminIp, out var address) || address.AddressFamily != AddressFamily.InterNetwork
        || address.ToString() != adminIp || adminIp == "0.0.0.0")
        throw new InvalidOperationException("AZURE_SQL_ADMIN_IP must be a nonzero public IPv4 address.");

    using (var account = await Az("account", "show"))
        if (!string.Equals(account.RootElement.GetProperty("id").GetString(), subscription, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Azure CLI subscription differs from azd.");
    using (var user = await Az("ad", "signed-in-user", "show"))
        if (Guid.Parse(user.RootElement.GetProperty("id").GetString()!) != expectedAdmin)
            throw new InvalidOperationException("Azure CLI user differs from the configured SQL administrator.");
    using (var container = await Az("containerapp", "show", "--resource-group", group, "--name", app, "--subscription", subscription))
        if (Guid.Parse(container.RootElement.GetProperty("identity").GetProperty("principalId").GetString()!) != principalId)
            throw new InvalidOperationException("Container App identity differs from the provisioned output.");

    Guid clientId = default;
    for (var attempt = 0; attempt < 12; attempt++)
    {
        try
        {
            using var sp = await Az("ad", "sp", "show", "--id", principalId.ToString());
            if (Guid.Parse(sp.RootElement.GetProperty("id").GetString()!) != principalId)
                throw new InvalidOperationException("Directory returned a different service principal.");
            clientId = Guid.Parse(sp.RootElement.GetProperty("appId").GetString()!);
            break;
        }
        catch (InvalidOperationException) when (attempt < 11)
        {
            Console.WriteLine("Waiting for the managed identity in Microsoft Entra ID...");
            await Task.Delay(TimeSpan.FromSeconds(10));
        }
    }

    var rule = "Bootstrap-" + Guid.NewGuid().ToString("N");
    var created = false;
    try
    {
        using (var result = await Az("sql", "server", "firewall-rule", "create", "--resource-group", group,
            "--server", server, "--name", rule, "--start-ip-address", adminIp, "--end-ip-address", adminIp, "--subscription", subscription)) { }
        created = true;
        using var token = await Az("account", "get-access-token", "--resource", "https://database.windows.net/", "--subscription", subscription);
        var connectionString = new SqlConnectionStringBuilder
        {
            DataSource = $"tcp:{fqdn},1433", InitialCatalog = database, Encrypt = SqlConnectionEncryptOption.Mandatory,
            TrustServerCertificate = false, ConnectTimeout = 15
        }.ConnectionString;
        await using var connection = new SqlConnection(connectionString) { AccessToken = token.RootElement.GetProperty("accessToken").GetString() };
        for (var attempt = 0; ; attempt++)
        {
            try { await connection.OpenAsync(); break; }
            catch (SqlException) when (attempt < 17)
            {
                Console.WriteLine("Waiting for SQL firewall and database access...");
                await Task.Delay(TimeSpan.FromSeconds(10));
            }
        }
        await using var command = connection.CreateCommand();
        command.CommandText = """
            DECLARE @sid binary(16) = CONVERT(binary(16), @clientId);
            IF EXISTS (SELECT 1 FROM sys.database_principals WHERE name = @name AND (sid <> @sid OR type <> 'E'))
                THROW 50001, 'A different database principal already has the Container App name; resolve it manually.', 1;
            IF NOT EXISTS (SELECT 1 FROM sys.database_principals WHERE name = @name)
            BEGIN
                DECLARE @create nvarchar(max) = N'CREATE USER ' + QUOTENAME(@name) + N' WITH SID = ' + CONVERT(varchar(34), @sid, 1) + N', TYPE = E';
                EXEC (@create);
            END;
            DECLARE @sql nvarchar(max) = N'';
            IF COALESCE(IS_ROLEMEMBER('db_datareader', @name), 0) <> 1
                SET @sql += N'ALTER ROLE [db_datareader] ADD MEMBER ' + QUOTENAME(@name) + N';';
            IF COALESCE(IS_ROLEMEMBER('db_datawriter', @name), 0) <> 1
                SET @sql += N'ALTER ROLE [db_datawriter] ADD MEMBER ' + QUOTENAME(@name) + N';';
            IF COALESCE(IS_ROLEMEMBER('db_ddladmin', @name), 0) <> 1
                SET @sql += N'ALTER ROLE [db_ddladmin] ADD MEMBER ' + QUOTENAME(@name) + N';';
            EXEC (@sql);
            """;
        command.Parameters.Add("@name", SqlDbType.NVarChar, 128).Value = app;
        command.Parameters.Add("@clientId", SqlDbType.UniqueIdentifier).Value = clientId;
        await command.ExecuteNonQueryAsync();
        Console.WriteLine("SQL managed identity user and database roles configured.");
    }
    finally
    {
        if (created)
        {
            try
            {
                using var result = await Az("sql", "server", "firewall-rule", "delete", "--resource-group", group,
                    "--server", server, "--name", rule, "--subscription", subscription, "--yes");
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"WARNING: remove temporary SQL firewall rule {rule} manually: {ex.Message}");
                throw;
            }
        }
    }
}

static async Task<JsonDocument> Az(params string[] args)
{
    var windows = OperatingSystem.IsWindows();
    var start = new ProcessStartInfo(windows ? "cmd.exe" : "az") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
    if (windows) { start.ArgumentList.Add("/d"); start.ArgumentList.Add("/c"); start.ArgumentList.Add("az"); }
    foreach (var arg in args) start.ArgumentList.Add(arg);
    start.ArgumentList.Add("--output"); start.ArgumentList.Add("json"); start.ArgumentList.Add("--only-show-errors");
    using var process = Process.Start(start) ?? throw new InvalidOperationException("Unable to start Azure CLI.");
    var stdout = process.StandardOutput.ReadToEndAsync();
    var stderr = process.StandardError.ReadToEndAsync();
    await process.WaitForExitAsync();
    var output = await stdout;
    var errors = await stderr;
    if (process.ExitCode != 0)
        throw new InvalidOperationException($"Azure CLI {string.Join(' ', args.Take(3))} failed: {errors.Trim()}");
    return JsonDocument.Parse(string.IsNullOrWhiteSpace(output) ? "null" : output);
}
