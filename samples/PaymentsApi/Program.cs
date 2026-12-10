using System.Text.Json.Serialization;
using Npgsql;
using PaymentsApi;
using Semavex.BlockFlow;
using Semavex.BlockFlow.PostgreSql;

// dotnet run -- generate-key prints a new master key.
if (args is ["generate-key"])
{
    Console.WriteLine(Convert.ToBase64String(LocalKeyProvider.GenerateKey()));
    return;
}

var builder = WebApplication.CreateBuilder(args);
var settings = builder.Configuration.GetSection("BlockFlow");

// The master key wraps every entity's data key. Keep it in a secret store, never in the database.
var masterKey = settings["MasterKey"] is { Length: > 0 } configured
    ? Convert.FromBase64String(configured)
    : throw new InvalidOperationException(
        "Set BlockFlow:MasterKey to a key from 'dotnet run -- generate-key', for example with " +
        "'dotnet user-secrets set BlockFlow:MasterKey <key>'. See the sample's README.");

// One data source for BlockFlow and the application's own tables, so they can share transactions.
var dataSource = NpgsqlDataSource.Create(builder.Configuration.GetConnectionString("Payments")!);
builder.Services.AddSingleton(dataSource);
builder.Services.AddSingleton<AccountBalances>();

builder.Services.AddBlockFlow(blockFlow => blockFlow
    .UsePostgreSql(dataSource)
    .UseKeyProvider(new LocalKeyProvider(settings["MasterKeyId"] ?? "sample-1", masterKey))

    // Files are fine for trying things out, but anyone who can write to the directory can delete
    // them. In production, use UseS3ObjectLockAnchor from Semavex.BlockFlow.Anchors.S3.
    .UseAnchor(new FileSystemAnchor(settings["CheckpointDirectory"] ?? "checkpoints"))
    .CreateCheckpointsEvery(settings.GetValue("CheckpointInterval", TimeSpan.FromMinutes(5)))
    .AddEntity<Payer>()
    .AddEntity<Payment>());

builder.Services.ConfigureHttpJsonOptions(options =>
    options.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));
builder.Services.AddProblemDetails();

var app = builder.Build();

// Safe on every startup: creates what's missing and leaves the rest.
await app.Services.EnsureBlockFlowSchemaAsync();
await app.Services.GetRequiredService<AccountBalances>().EnsureTableAsync(CancellationToken.None);

app.UseExceptionHandler();
app.MapPayers();
app.MapPayments();
app.MapAudit();

app.Run();
