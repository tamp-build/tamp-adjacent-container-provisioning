namespace Tamp.AdjacentContainer.Provisioning;

/// <summary>
/// CI-side companion to <c>Tamp.AdjacentContainer</c>. Builds a deterministic
/// <c>docker-compose</c> YAML for sidecar resources (Postgres, Azurite,
/// Service Bus emulator) and computes the env-var contract that
/// <c>Tamp.AdjacentContainer</c>'s fixture-side code reads.
/// </summary>
/// <remarks>
/// <para>
/// <b>Design choice — library produces specs, adopter runs lifecycle.</b>
/// This library does NOT shell out to <c>docker compose</c>. Instead it produces
/// an <see cref="AdjacentSidecarsSpec"/> containing the YAML and the env-var
/// dictionary, and the adopter wires <c>docker compose up / down</c> through
/// <see cref="Tamp"/>'s existing facade (<c>Tamp.Docker.V27.Docker.Compose</c>)
/// into target-graph dependencies + <c>AssuredAfterFailure</c> cleanup. The
/// resulting Build.cs is more verbose but composes cleanly with Tamp's runner
/// and produces typed <see cref="CommandPlan"/> objects for dry-run support.
/// </para>
/// <para>
/// <b>Ports are explicit, not dynamic.</b> CI agents typically have nothing else
/// on the standard sidecar ports (5432 for Postgres, 10000-10002 for Azurite,
/// 5672 for Service Bus emulator), so the default behavior is to pin the
/// canonical port. Adopters with port conflicts override per-resource
/// (<c>WithPostgres(p =&gt; p.WithHostPort(54399))</c>).
/// </para>
/// </remarks>
public static class AdjacentSidecars
{
    /// <summary>Start building a sidecar-provisioning spec.</summary>
    public static AdjacentSidecarsBuilder ProvisionAll() => new();
}

/// <summary>Fluent builder for a sidecar set.</summary>
public sealed class AdjacentSidecarsBuilder
{
    private string _projectName = "tamp-sidecars";
    private PostgresSidecar? _postgres;
    private AzuriteSidecar? _azurite;
    private ServiceBusEmulatorSidecar? _serviceBus;
    private bool _perWorker = true;
    private string? _workerScopeId;

    /// <summary>
    /// Override the <c>docker compose</c> project name (default <c>tamp-sidecars</c>).
    /// Pin a unique name when multiple Tamp builds run on the same agent so their
    /// sidecar containers don't collide.
    /// </summary>
    public AdjacentSidecarsBuilder WithProjectName(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("project name must not be empty.", nameof(name));
        _projectName = name;
        return this;
    }

    /// <summary>
    /// #18 parallel-safety (correct-by-default): when enabled (default), the compose project name is
    /// suffixed with a per-worker discriminator and non-overridden host ports are shifted into this
    /// worker's port band, so N worktrees can provision the same sidecar set concurrently without
    /// name/port collisions. Disable for a deliberately shared / fixed-port set-up.
    /// </summary>
    public AdjacentSidecarsBuilder WithPerWorker(bool on = true)
    {
        _perWorker = on;
        return this;
    }

    /// <summary>Pin the per-worker discriminator explicitly (implies per-worker on). Default auto-resolves via <c>TAMP_WORKER_ID</c> → worktree hash.</summary>
    public AdjacentSidecarsBuilder WithWorkerScope(string discriminator)
    {
        if (string.IsNullOrWhiteSpace(discriminator))
            throw new ArgumentException("worker scope must not be empty.", nameof(discriminator));
        _workerScopeId = discriminator;
        _perWorker = true;
        return this;
    }

    /// <summary>Provision a Postgres sidecar. Default image <c>postgres:16-alpine</c>, port <c>5432</c>, db/user/pwd <c>tamp_test/tamp/tamp</c>.</summary>
    public AdjacentSidecarsBuilder WithPostgres(Action<PostgresSidecar>? configure = null)
    {
        _postgres = new PostgresSidecar();
        configure?.Invoke(_postgres);
        return this;
    }

    /// <summary>Provision an Azurite sidecar (Azure Storage emulator). Default image <c>mcr.microsoft.com/azure-storage/azurite:latest</c>, blob:10000 / queue:10001 / table:10002.</summary>
    public AdjacentSidecarsBuilder WithAzurite(Action<AzuriteSidecar>? configure = null)
    {
        _azurite = new AzuriteSidecar();
        configure?.Invoke(_azurite);
        return this;
    }

    /// <summary>
    /// Provision a Service Bus emulator sidecar. Default image <c>mcr.microsoft.com/azure-messaging/servicebus-emulator:latest</c>,
    /// AMQP port <c>5672</c>, management and health port <c>5300</c>. The emulator stores its data in SQL Server, so this also
    /// provisions a SQL Server service, plus a small readiness service for <c>docker compose up --wait</c> to wait on.
    /// The SQL Server <c>sa</c> password is required: see <see cref="ServiceBusEmulatorSidecar.SqlPassword"/>.
    /// </summary>
    public AdjacentSidecarsBuilder WithServiceBusEmulator(Action<ServiceBusEmulatorSidecar>? configure = null)
    {
        _serviceBus = new ServiceBusEmulatorSidecar();
        configure?.Invoke(_serviceBus);
        return this;
    }

    /// <summary>
    /// Materialize the spec. Idempotent — call repeatedly to get byte-identical YAML and
    /// env-var dictionaries (useful for "did the compose change?" diffing in CI).
    /// </summary>
    public AdjacentSidecarsSpec Build()
    {
        if (_postgres is null && _azurite is null && _serviceBus is null)
            throw new InvalidOperationException(
                "At least one sidecar must be configured (call WithPostgres / WithAzurite / WithServiceBusEmulator).");

        // #18: derive the per-worker discriminator + port band; suffix the project name and shift
        // non-overridden host ports so parallel worktrees don't collide. Idempotent across Build()s.
        var scope = _perWorker ? (_workerScopeId ?? WorkerScope.Discriminator()) : null;
        if (string.IsNullOrWhiteSpace(scope)) scope = null;

        var effectiveProjectName = scope is null ? _projectName : $"{_projectName}-{scope}";
        if (scope is not null)
        {
            var offset = WorkerScope.PortOffset(scope);
            _postgres?.ApplyWorkerPortOffset(offset);
            _azurite?.ApplyWorkerPortOffset(offset);
            _serviceBus?.ApplyWorkerPortOffset(offset);
        }

        var yaml = ComposeWriter.Write(effectiveProjectName, _postgres, _azurite, _serviceBus);
        var env = EnvWriter.Build(_postgres, _azurite, _serviceBus);
        return new AdjacentSidecarsSpec(effectiveProjectName, yaml, env);
    }
}

/// <summary>
/// Materialized output of the builder. Holds the project name, the compose YAML, and the
/// dictionary of env vars to export before <c>Tamp.AdjacentContainer</c>'s fixture-side
/// <c>AcquireAsync</c> runs.
/// </summary>
public sealed class AdjacentSidecarsSpec
{
    internal AdjacentSidecarsSpec(string projectName, string composeYaml, IReadOnlyDictionary<string, string> exportedEnvVars)
    {
        ProjectName = projectName;
        ComposeYaml = composeYaml;
        ExportedEnvVars = exportedEnvVars;
    }

    /// <summary>The <c>docker compose -p &lt;name&gt;</c> project name. Pin to a unique value when running multiple Tamp builds on the same agent.</summary>
    public string ProjectName { get; }

    /// <summary>The generated <c>docker-compose.yml</c> content. Write to disk before invoking <c>docker compose up</c>.</summary>
    public string ComposeYaml { get; }

    /// <summary>
    /// Environment variables to export on the test process. Keys match the contract
    /// <c>Tamp.AdjacentContainer</c> reads (<c>TAMP_PG_CONNECTION</c>,
    /// <c>TAMP_AZURITE_CONNECTION</c>, <c>TAMP_SBUS_CONNECTION</c>).
    /// </summary>
    public IReadOnlyDictionary<string, string> ExportedEnvVars { get; }

    /// <summary>
    /// Apply <see cref="ExportedEnvVars"/> to the current process via
    /// <see cref="Environment.SetEnvironmentVariable(string, string?)"/>. Useful when the Tamp
    /// build target runs in-process and the test runner immediately follows.
    /// </summary>
    public AdjacentSidecarsSpec ApplyToProcessEnvironment()
    {
        foreach (var (k, v) in ExportedEnvVars)
            Environment.SetEnvironmentVariable(k, v);
        return this;
    }
}

// ────────────────────────────────────────────────────────────────────────────
//  Per-sidecar options classes
// ────────────────────────────────────────────────────────────────────────────

/// <summary>Postgres sidecar configuration. Default <c>postgres:16-alpine</c> on port 5432.</summary>
public sealed class PostgresSidecar
{
    private int _hostPort = 5432;
    private bool _hostPortExplicit;
    private bool _offsetApplied;

    public string Image { get; set; } = "postgres:16-alpine";
    public int HostPort { get => _hostPort; set { _hostPort = value; _hostPortExplicit = true; } }
    public string Database { get; set; } = "tamp_test";
    public string Username { get; set; } = "tamp";
    public string Password { get; set; } = "tamp";
    public string ServiceName { get; set; } = "postgres";

    public PostgresSidecar WithImage(string image) { Image = image; return this; }
    public PostgresSidecar WithHostPort(int port) { HostPort = port; return this; }
    public PostgresSidecar WithDatabase(string name) { Database = name; return this; }
    public PostgresSidecar WithUsername(string user) { Username = user; return this; }
    public PostgresSidecar WithPassword(string pwd) { Password = pwd; return this; }
    public PostgresSidecar WithServiceName(string name) { ServiceName = name; return this; }

    /// <summary>#18: shift the (non-overridden) host port into this worker's band. Idempotent.</summary>
    internal void ApplyWorkerPortOffset(int offset)
    {
        if (_offsetApplied) return;
        _offsetApplied = true;
        if (!_hostPortExplicit) _hostPort += offset;
    }

    internal string ConnectionString() =>
        $"Host=localhost;Port={HostPort};Database={Database};Username={Username};Password={Password}";
}

/// <summary>Azurite sidecar configuration. Default <c>mcr.microsoft.com/azure-storage/azurite:latest</c>, blob:10000 / queue:10001 / table:10002.</summary>
public sealed class AzuriteSidecar
{
    private int _blobPort = 10000;
    private int _queuePort = 10001;
    private int _tablePort = 10002;
    private bool _blobExplicit, _queueExplicit, _tableExplicit;
    private bool _offsetApplied;

    public string Image { get; set; } = "mcr.microsoft.com/azure-storage/azurite:latest";
    public int BlobPort { get => _blobPort; set { _blobPort = value; _blobExplicit = true; } }
    public int QueuePort { get => _queuePort; set { _queuePort = value; _queueExplicit = true; } }
    public int TablePort { get => _tablePort; set { _tablePort = value; _tableExplicit = true; } }
    public string ServiceName { get; set; } = "azurite";

    public AzuriteSidecar WithImage(string image) { Image = image; return this; }
    public AzuriteSidecar WithBlobPort(int port) { BlobPort = port; return this; }
    public AzuriteSidecar WithQueuePort(int port) { QueuePort = port; return this; }
    public AzuriteSidecar WithTablePort(int port) { TablePort = port; return this; }
    public AzuriteSidecar WithServiceName(string name) { ServiceName = name; return this; }

    /// <summary>#18: shift the (non-overridden) host ports into this worker's band. Idempotent.</summary>
    internal void ApplyWorkerPortOffset(int offset)
    {
        if (_offsetApplied) return;
        _offsetApplied = true;
        if (!_blobExplicit) _blobPort += offset;
        if (!_queueExplicit) _queuePort += offset;
        if (!_tableExplicit) _tablePort += offset;
    }

    // Azurite's default account is well-known and documented in the image:
    // https://learn.microsoft.com/en-us/azure/storage/common/storage-use-azurite#well-known-storage-account-and-key
    internal const string DefaultAccountName = "devstoreaccount1";
    internal const string DefaultAccountKey =
        "Eby8vdM02xNOcqFlqUwJPLlmEtlCDXJ1OUzFT50uSRZ6IFsuFq2UVErCz4I6tq/K1SZFPTOtr/KBHBeksoGMGw==";

    internal string ConnectionString() =>
        $"DefaultEndpointsProtocol=http;" +
        $"AccountName={DefaultAccountName};" +
        $"AccountKey={DefaultAccountKey};" +
        $"BlobEndpoint=http://localhost:{BlobPort}/{DefaultAccountName};" +
        $"QueueEndpoint=http://localhost:{QueuePort}/{DefaultAccountName};" +
        $"TableEndpoint=http://localhost:{TablePort}/{DefaultAccountName};";
}

/// <summary>
/// Service Bus emulator sidecar. Default <c>mcr.microsoft.com/azure-messaging/servicebus-emulator:latest</c> on port 5672.
/// </summary>
/// <remarks>
/// Three compose services are generated: the emulator, the SQL Server it stores its data in, and a readiness
/// service. The emulator image has no shell and no HTTP client, so it cannot run a healthcheck of its own; the
/// readiness service becomes healthy when the emulator's <c>/health</c> endpoint answers 200, which gives
/// <c>docker compose up --wait</c> something to wait for. It runs from the SQL Server image, so nothing else is pulled.
/// </remarks>
public sealed class ServiceBusEmulatorSidecar
{
    private int _hostPort = 5672;
    private int _managementHostPort = 5300;
    private bool _hostPortExplicit, _managementHostPortExplicit;
    private bool _offsetApplied;
    private string? _sqlPassword;
    private int? _sqlWaitIntervalSeconds;

    public string Image { get; set; } = "mcr.microsoft.com/azure-messaging/servicebus-emulator:latest";
    public int HostPort { get => _hostPort; set { _hostPort = value; _hostPortExplicit = true; } }

    /// <summary>Host port for the emulator's management API and <c>/health</c> endpoint (container port 5300).</summary>
    public int ManagementHostPort { get => _managementHostPort; set { _managementHostPort = value; _managementHostPortExplicit = true; } }

    /// <summary>Compose service name of the emulator. The readiness service is named <c>{ServiceName}-ready</c>.</summary>
    public string ServiceName { get; set; } = "servicebus";
    /// <summary>
    /// Optional path to a Service Bus emulator config file (<c>Config.json</c>). When set,
    /// the compose YAML mounts it into the container at <c>/ServiceBus_Emulator/ConfigFiles/Config.json</c>.
    /// </summary>
    public string? ConfigJsonPath { get; set; }

    /// <summary>
    /// Value of <c>ACCEPT_EULA</c> for both the emulator and SQL Server. <c>Y</c> (the default) accepts the license
    /// terms of both products.
    /// </summary>
    public string EmulatorAcceptEula { get; set; } = "Y";

    /// <summary>
    /// SQL Server image. The readiness service runs from it too, so it must contain <c>/bin/bash</c>, as Microsoft's
    /// SQL Server images do.
    /// </summary>
    public string SqlImage { get; set; } = "mcr.microsoft.com/mssql/server:2022-latest";

    /// <summary>Compose service name of the SQL Server, which is also its host name for the emulator.</summary>
    public string SqlServiceName { get; set; } = "mssql";

    /// <summary>
    /// SQL Server <c>sa</c> password, given to both SQL Server and the emulator. There is no default. When it is
    /// <c>null</c>, the compose file reads the <c>MSSQL_SA_PASSWORD</c> environment variable, and <c>docker compose</c>
    /// stops with an error if that is not set. When it is set, its value is written into the compose YAML.
    /// SQL Server refuses to start with a password that does not meet its password policy.
    /// </summary>
    public string? SqlPassword
    {
        get => _sqlPassword;
        set
        {
            if (value is not null && string.IsNullOrWhiteSpace(value))
                throw new ArgumentException("SQL Server password must not be empty.", nameof(value));
            _sqlPassword = value;
        }
    }

    /// <summary>
    /// Seconds the emulator waits before its first attempt to reach SQL Server (<c>SQL_WAIT_INTERVAL</c>). <c>null</c>
    /// keeps the image's own default. The emulator is only started once SQL Server is healthy, so a low value is safe.
    /// </summary>
    public int? SqlWaitIntervalSeconds
    {
        get => _sqlWaitIntervalSeconds;
        set
        {
            if (value is < 1)
                throw new ArgumentOutOfRangeException(nameof(value), value, "SQL wait interval must be at least 1 second.");
            _sqlWaitIntervalSeconds = value;
        }
    }

    public ServiceBusEmulatorSidecar WithImage(string image) { Image = image; return this; }
    public ServiceBusEmulatorSidecar WithHostPort(int port) { HostPort = port; return this; }
    /// <summary>Sets <see cref="ManagementHostPort"/>.</summary>
    public ServiceBusEmulatorSidecar WithManagementHostPort(int port) { ManagementHostPort = port; return this; }
    public ServiceBusEmulatorSidecar WithServiceName(string name) { ServiceName = name; return this; }
    public ServiceBusEmulatorSidecar WithConfigJson(string path) { ConfigJsonPath = path; return this; }
    /// <summary>Sets <see cref="SqlImage"/>.</summary>
    public ServiceBusEmulatorSidecar WithSqlImage(string image) { SqlImage = image; return this; }
    /// <summary>Sets <see cref="SqlServiceName"/>.</summary>
    public ServiceBusEmulatorSidecar WithSqlServiceName(string name) { SqlServiceName = name; return this; }
    /// <summary>Sets <see cref="SqlPassword"/>.</summary>
    public ServiceBusEmulatorSidecar WithSqlPassword(string pwd) { SqlPassword = pwd; return this; }
    /// <summary>Sets <see cref="SqlWaitIntervalSeconds"/>.</summary>
    public ServiceBusEmulatorSidecar WithSqlWaitInterval(int seconds) { SqlWaitIntervalSeconds = seconds; return this; }

    /// <summary>#18: shift the (non-overridden) host ports into this worker's band. Idempotent.</summary>
    internal void ApplyWorkerPortOffset(int offset)
    {
        if (_offsetApplied) return;
        _offsetApplied = true;
        if (!_hostPortExplicit) _hostPort += offset;
        if (!_managementHostPortExplicit) _managementHostPort += offset;
    }

    internal string ConnectionString() =>
        $"Endpoint=sb://localhost:{HostPort}/;" +
        $"SharedAccessKeyName=RootManageSharedAccessKey;" +
        $"SharedAccessKey=SAS_KEY_VALUE;UseDevelopmentEmulator=true;";
}
