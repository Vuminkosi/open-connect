using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using OpenConnect.Core;
using OpenConnect.Persistence.EFCore.Configuration;
using OpenConnect.Persistence.EFCore.Context;
using OpenConnect.Persistence.EFCore.DependencyInjection;
using OpenConnect.Persistence.EFCore.Outbox;
using OpenConnect.Transport.Nats;
using OpenConnect.WorkerHosts.Outbox;

var builder = Host.CreateApplicationBuilder(args);
OpenConnect.Bootstrap.PostgresSecretConfiguration.Add(builder.Configuration,
    Environment.GetEnvironmentVariable("OPENCONNECT_POSTGRES_PASSWORD_FILE"), "WorkerHosts:Outbox:ConnectionString");
OpenConnect.Bootstrap.NatsSecretConfiguration.Add(builder.Configuration,
    Environment.GetEnvironmentVariable("OPENCONNECT_NATS_PASSWORD_FILE"), "WorkerHosts:Outbox:NatsUrl",
    builder.Configuration["OPENCONNECT_NATS_USER"] ?? "openconnect_app");

var outboxTenantFile = Environment.GetEnvironmentVariable("OPENCONNECT_OUTBOX_TENANT_FILE");
if (outboxTenantFile is not null)
{
    if (!Path.IsPathFullyQualified(outboxTenantFile) || new FileInfo(outboxTenantFile).Length != 26)
        throw new InvalidOperationException("outbox_identity_file_invalid");
    var tenant = File.ReadAllText(outboxTenantFile);
    if (tenant.Length != 26 || !string.Equals(OpenConnect.Abstractions.Ulid.Parse(tenant).ToString(), tenant, StringComparison.Ordinal) ||
        tenant == "00000000000000000000000000")
        throw new InvalidOperationException("outbox_identity_file_invalid");
    var configuredTenant = builder.Configuration["WorkerHosts:Outbox:TenantUlid"];
    if (!string.IsNullOrEmpty(configuredTenant) && !string.Equals(configuredTenant, tenant, StringComparison.Ordinal))
        throw new InvalidOperationException("outbox_identity_conflict");
    builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["WorkerHosts:Outbox:TenantUlid"] = tenant });
}

builder.Services.AddOpenConnect();
builder.Services.AddOptions<OutboxWorkerOptions>()
    .Bind(builder.Configuration.GetSection(OutboxWorkerOptions.SectionName))
    .ValidateOnStart();
builder.Services.AddSingleton<IValidateOptions<OutboxWorkerOptions>, OutboxWorkerOptionsValidator>();

var provider = builder.Configuration.GetValue<string>($"{OutboxWorkerOptions.SectionName}:DatabaseProvider") ?? "npgsql";
var connectionString = builder.Configuration.GetValue<string>($"{OutboxWorkerOptions.SectionName}:ConnectionString") ?? string.Empty;
if (string.Equals(provider, "sqlite", StringComparison.OrdinalIgnoreCase))
    builder.Services.AddDbContext<OpenConnectDbContext>(options => options.UseSqlite(connectionString));
else if (string.Equals(provider, "npgsql", StringComparison.OrdinalIgnoreCase)
    || string.Equals(provider, "postgres", StringComparison.OrdinalIgnoreCase))
    builder.Services.AddDbContext<OpenConnectDbContext>(options => options.UseNpgsql(connectionString));
else if (string.Equals(provider, "sqlserver", StringComparison.OrdinalIgnoreCase))
    builder.Services.AddDbContext<OpenConnectDbContext>(options => options.UseSqlServer(connectionString));
else
    throw new InvalidOperationException("outbox_db_provider_invalid: DatabaseProvider must be npgsql, postgres, sqlserver, or sqlite.");

builder.Services.AddOpenConnectEntityFramework<OpenConnectDbContext>(ef =>
{
    ef.Schema = "openconnect";
    ef.Migrations = OpenConnectMigrationMode.Manual;
    ef.ValidateSchema = OpenConnectSchemaValidationMode.ValidateModel;
});

var natsUrl = builder.Configuration.GetValue<string>($"{OutboxWorkerOptions.SectionName}:NatsUrl") ?? "nats://localhost:4222";
builder.Services.AddSingleton(_ => new NatsJetStreamPublisher(natsUrl, "openconnect-outbox-host"));
builder.Services.AddSingleton<IJetStreamPublisher>(services => services.GetRequiredService<NatsJetStreamPublisher>());
builder.Services.AddSingleton(services => new NatsPublisher(services.GetRequiredService<IJetStreamPublisher>()));
builder.Services.AddSingleton<ICommittedOutboxPublisher, CommittedOutboxPublisher>();
builder.Services.AddScoped<OutboxBatchDispatcher>();
builder.Services.AddHostedService<OutboxDispatcherService>();

var host = builder.Build();
host.Run();
