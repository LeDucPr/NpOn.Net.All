using System.Collections.Frozen;
using System.Text;
using Common.Extensions.NpOn.CommonEnums.AppConfigEnums;
using Common.Extensions.NpOn.CommonMode;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using NpOn.Grpc.Auth;

namespace NpOn.Hosting.AspNetCore;

/// <summary>
/// Validates that sample development secrets, weak keys, and default database/broker passwords
/// are not active when <c>App:IsDevEnvironment</c> resolves to <see langword="false"/>.
/// Exempts Edge Gateways (<c>NpOn.SSO</c> / <see cref="HttpEdgeProgram"/>) from requiring a JWT issuer private key;
/// asymmetric JWT private keys belong exclusively to <c>AccountService</c>.
/// </summary>
public static class ProductionSecretGuard
{
    public const int MinimumProductionSecretLength = 32;

    public const string SampleInterServiceSecretKey =
        InterServiceTokenService.DefaultDevPlaceholderSecret;

    public const string SampleCertPassword = "NpOn_V3_Dev_Cert_Password";
    private const string LegacySampleCertPassword = "NpOn_V2_Cert_Password";
    public const string SampleKafkaSaslPassword = "npon_admin_pass";

    private const string SampleRedisPassword = "NpOn.Net-V2_Dragonfly";
    private const string SampleKafkaSaslUsername = "npon_admin";

    private static readonly FrozenSet<string> SampleSqlPasswords =
        new[] { "password", "yugabyte", "root", "123456" }.ToFrozenSet(StringComparer.Ordinal);

    private static readonly FrozenSet<string> SampleRedisPasswords =
        new[] { SampleRedisPassword, "NpOn.Net-V3_Dragonfly", "password", "123456" }.ToFrozenSet(StringComparer.Ordinal);

    private static readonly FrozenSet<string> SampleUriPasswords =
        new[] { "password", "admin", "minioadmin", "123456" }.ToFrozenSet(StringComparer.Ordinal);

    private static readonly string[] ConnectionListDelimiters = ["||", "\r\n", "\n"];

    public static bool ResolveIsDevEnvironment(
        IConfiguration configuration,
        IHostEnvironment? hostEnvironment = null)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        string? configured = configuration["App:IsDevEnvironment"];
        if (!string.IsNullOrWhiteSpace(configured) &&
            bool.TryParse(configured.Trim(), out bool isDevEnvironment))
        {
            return isDevEnvironment;
        }

        return hostEnvironment?.IsDevelopment() ?? false;
    }

    public static bool ShouldRequireJwtIssuerPrivateKey(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        string? appName = configuration["App:Name"];
        return string.Equals(appName?.Trim(), "AccountService", StringComparison.OrdinalIgnoreCase);
    }

    public static IReadOnlyList<string> Validate(
        IConfiguration configuration,
        IHostEnvironment? hostEnvironment = null,
        bool requireJwtIssuerPrivateKey = false)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        if (ResolveIsDevEnvironment(configuration, hostEnvironment))
        {
            return [];
        }

        var violations = new List<string>();
        EInterServiceAuthMode authMode = ResolveAuthMode(configuration);

        ValidateInterServiceJwtSecret(configuration, authMode, violations);
        ValidateJwtIssuerPrivateKey(configuration, requireJwtIssuerPrivateKey, violations);
        ValidateMtlsCertificatePasswords(configuration, authMode, violations);
        ValidateDatabaseCredentials(configuration, violations);
        ValidateMessagingCredentials(configuration, violations);

        return violations;
    }

    public static void ValidateOrThrow(
        IConfiguration configuration,
        IHostEnvironment? hostEnvironment = null,
        bool requireJwtIssuerPrivateKey = false)
    {
        IReadOnlyList<string> violations = Validate(configuration, hostEnvironment, requireJwtIssuerPrivateKey);
        if (violations.Count == 0)
        {
            return;
        }

        string details = string.Join("; ", violations);
        throw new InvalidOperationException(
            $"Production secret guard rejected startup because App:IsDevEnvironment is false and insecure or sample development credentials are configured. Violated keys: {details}");
    }

    private static EInterServiceAuthMode ResolveAuthMode(IConfiguration configuration)
    {
        string? configured = configuration["InterService:AuthMode"];
        if (!string.IsNullOrWhiteSpace(configured))
        {
            string trimmed = configured.Trim();
            EInterServiceAuthMode? parsed = trimmed.ToEnum<EInterServiceAuthMode>()
                                            ?? trimmed.IntAsStringToEnum<EInterServiceAuthMode>();
            if (parsed.HasValue)
                return parsed.Value;
        }

        bool useMtlsFallback = configuration["InterService:UseMtls"].AsDefaultBool();
        return useMtlsFallback ? EInterServiceAuthMode.Mtls : EInterServiceAuthMode.Jwt;
    }

    private static void ValidateInterServiceJwtSecret(
        IConfiguration configuration,
        EInterServiceAuthMode authMode,
        List<string> violations)
    {
        const string keyName = "InterService:Jwt:SecretKey";
        string? secret = configuration[keyName];

        if (string.IsNullOrWhiteSpace(secret))
        {
            violations.Add($"{keyName} (missing or empty)");
            return;
        }

        string trimmed = secret.Trim();
        if (string.Equals(trimmed, SampleInterServiceSecretKey, StringComparison.Ordinal))
        {
            violations.Add($"{keyName} (sample development secret must be replaced)");
            return;
        }

        if (authMode == EInterServiceAuthMode.Jwt && trimmed.Length < MinimumProductionSecretLength)
        {
            violations.Add($"{keyName} (must be at least {MinimumProductionSecretLength} characters for Jwt auth mode)");
        }
    }

    private static void ValidateJwtIssuerPrivateKey(
        IConfiguration configuration,
        bool requireJwtIssuerPrivateKey,
        List<string> violations)
    {
        if (!requireJwtIssuerPrivateKey)
        {
            return;
        }

        bool allowEphemeral = configuration["JwtIssuer:AllowEphemeralDevKey"].AsDefaultBool();
        if (allowEphemeral)
        {
            violations.Add("JwtIssuer:AllowEphemeralDevKey (ephemeral key generation is forbidden outside Development)");
        }

        string? pem = configuration["JwtIssuer:PrivateKeyPem"];
        string? path = configuration["JwtIssuer:PrivateKeyPath"];
        if (string.IsNullOrWhiteSpace(pem) && string.IsNullOrWhiteSpace(path))
        {
            violations.Add("JwtIssuer:PrivateKeyPem / JwtIssuer:PrivateKeyPath (asymmetric private key required for AccountService in Production)");
        }
    }

    private static void ValidateMtlsCertificatePasswords(
        IConfiguration configuration,
        EInterServiceAuthMode authMode,
        List<string> violations)
    {
        if (authMode != EInterServiceAuthMode.Mtls)
            return;

        ValidateCertificatePasswordKey(configuration, "InterService:Certificate:Client:Password", violations);
        ValidateCertificatePasswordKey(configuration, "InterService:Certificate:Server:Password", violations);
    }

    private static void ValidateCertificatePasswordKey(
        IConfiguration configuration,
        string keyName,
        List<string> violations)
    {
        string? value = configuration[keyName];
        if (string.IsNullOrWhiteSpace(value))
        {
            violations.Add($"{keyName} (missing or empty for Mtls auth mode)");
            return;
        }

        string trimmed = value.Trim();
        if (string.Equals(trimmed, SampleCertPassword, StringComparison.Ordinal) ||
            string.Equals(trimmed, LegacySampleCertPassword, StringComparison.Ordinal))
        {
            violations.Add($"{keyName} (sample development certificate password must be replaced)");
        }
    }

    private static void ValidateDatabaseCredentials(IConfiguration configuration, List<string> violations)
    {
        if (IsSectionEnabled(configuration, "Databases:Postgres:Enabled"))
        {
            ValidateSemicolonOrUriConnection(configuration, "Databases:Postgres:ConnectionString", violations);
            ValidateSemicolonOrUriConnection(configuration, "Databases:Postgres:ReadReplicaConnectionStrings", violations);
        }

        if (IsSectionEnabled(configuration, "Databases:ClickHouse:Enabled"))
        {
            ValidateSemicolonOrUriConnection(configuration, "Databases:ClickHouse:ConnectionString", violations);
            ValidateSemicolonOrUriConnection(configuration, "Databases:ClickHouse:ReadReplicaConnectionStrings", violations);
        }

        if (IsSectionEnabled(configuration, "Databases:Mssql:Enabled"))
        {
            ValidateSemicolonOrUriConnection(configuration, "Databases:Mssql:ConnectionString", violations);
            ValidateSemicolonOrUriConnection(configuration, "Databases:Mssql:ReadReplicaConnectionStrings", violations);
        }

        if (IsSectionEnabled(configuration, "Databases:MySql:Enabled"))
        {
            ValidateSemicolonOrUriConnection(configuration, "Databases:MySql:ConnectionString", violations);
            ValidateSemicolonOrUriConnection(configuration, "Databases:MySql:ReadReplicaConnectionStrings", violations);
        }

        if (IsSectionEnabled(configuration, "Databases:YugaBytePg:Enabled"))
        {
            ValidateSemicolonOrUriConnection(configuration, "Databases:YugaBytePg:ConnectionStrings", violations);
        }

        if (IsSectionEnabled(configuration, "Databases:Cassandra:Enabled"))
        {
            ValidateSemicolonOrUriConnection(configuration, "Databases:Cassandra:ConnectionString", violations);
        }

        if (IsSectionEnabled(configuration, "Databases:Redis:Enabled"))
        {
            ValidateRedisConnection(configuration, "Databases:Redis:ConnectionString", violations);
        }

        if (IsSectionEnabled(configuration, "Databases:MongoDb:Enabled"))
        {
            ValidateUriOrKeyValueConnection(configuration, "Databases:MongoDb:ConnectionString", violations);
        }

        if (IsSectionEnabled(configuration, "Databases:Neo4j:Enabled"))
        {
            ValidateUriOrKeyValueConnection(configuration, "Databases:Neo4j:ConnectionString", violations);
        }

        if (IsSectionEnabled(configuration, "Databases:ElasticSearch:Enabled"))
        {
            ValidateUriOrKeyValueConnection(configuration, "Databases:ElasticSearch:ConnectionStrings", violations);
        }

        if (IsSectionEnabled(configuration, "Databases:MinIo:Enabled"))
        {
            ValidateMinIoCredentials(configuration, violations);
        }
    }

    private static void ValidateMessagingCredentials(IConfiguration configuration, List<string> violations)
    {
        if (IsSectionEnabled(configuration, "Messaging:RabbitMq:Enabled"))
        {
            ValidateRabbitMqConnection(configuration, violations);
        }

        if (IsSectionEnabled(configuration, "Messaging:Kafka:Enabled"))
        {
            ValidateKafkaCredentials(configuration, violations);
        }
    }

    private static bool IsSectionEnabled(IConfiguration configuration, string enabledKey) =>
        configuration[enabledKey].AsDefaultBool();

    private static void ValidateSemicolonOrUriConnection(
        IConfiguration configuration,
        string keyName,
        List<string> violations)
    {
        string? rawValue = configuration[keyName];
        if (string.IsNullOrWhiteSpace(rawValue))
            return;

        string[] segments = rawValue.Split(
            ConnectionListDelimiters,
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        foreach (string segment in segments)
        {
            if (TryExtractUriUserInfo(segment, out _, out string? uriPassword) &&
                uriPassword != null &&
                SampleSqlPasswords.Contains(uriPassword))
            {
                violations.Add($"{keyName} (sample development password must be replaced)");
                return;
            }

            if (TryExtractDelimitedKeyValuePassword(segment, ';', ["password", "pwd"], out string? kvPassword) &&
                kvPassword != null &&
                SampleSqlPasswords.Contains(kvPassword))
            {
                violations.Add($"{keyName} (sample development password must be replaced)");
                return;
            }
        }
    }

    private static void ValidateRedisConnection(
        IConfiguration configuration,
        string keyName,
        List<string> violations)
    {
        string? rawValue = configuration[keyName];
        if (string.IsNullOrWhiteSpace(rawValue))
            return;

        string trimmed = rawValue.Trim();

        if (TryExtractUriUserInfo(trimmed, out _, out string? uriPassword) &&
            uriPassword != null &&
            SampleRedisPasswords.Contains(uriPassword))
        {
            violations.Add($"{keyName} (sample development password must be replaced)");
            return;
        }

        if (TryExtractDelimitedKeyValuePassword(trimmed, ',', ["password"], out string? kvPassword) &&
            kvPassword != null &&
            SampleRedisPasswords.Contains(kvPassword))
        {
            violations.Add($"{keyName} (sample development password must be replaced)");
        }
    }

    private static void ValidateUriOrKeyValueConnection(
        IConfiguration configuration,
        string keyName,
        List<string> violations)
    {
        string? rawValue = configuration[keyName];
        if (string.IsNullOrWhiteSpace(rawValue))
            return;

        string[] segments = rawValue.Split(
            ConnectionListDelimiters,
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        foreach (string segment in segments)
        {
            if (TryCheckUriSegmentList(segment, SampleUriPasswords))
            {
                violations.Add($"{keyName} (sample development password must be replaced)");
                return;
            }

            if (TryExtractDelimitedKeyValuePassword(segment, ';', ["password", "pwd", "secretkey"], out string? kvPassword) &&
                kvPassword != null &&
                SampleUriPasswords.Contains(kvPassword))
            {
                violations.Add($"{keyName} (sample development password must be replaced)");
                return;
            }
        }
    }

    private static void ValidateMinIoCredentials(IConfiguration configuration, List<string> violations)
    {
        ValidateUriOrKeyValueConnection(configuration, "Databases:MinIo:ConnectionString", violations);

        const string accessKeyName = "Databases:MinIo:AccessKey";
        string? accessKey = configuration[accessKeyName];
        if (!string.IsNullOrWhiteSpace(accessKey) &&
            string.Equals(accessKey.Trim(), "minioadmin", StringComparison.Ordinal))
        {
            violations.Add($"{accessKeyName} (sample development access key must be replaced)");
        }

        const string secretKeyName = "Databases:MinIo:SecretKey";
        string? secretKey = configuration[secretKeyName];
        if (!string.IsNullOrWhiteSpace(secretKey))
        {
            string trimmedSecret = secretKey.Trim();
            if (string.Equals(trimmedSecret, "minioadmin", StringComparison.Ordinal) ||
                string.Equals(trimmedSecret, "password", StringComparison.Ordinal))
            {
                violations.Add($"{secretKeyName} (sample development secret key must be replaced)");
            }
        }
    }

    private static void ValidateRabbitMqConnection(IConfiguration configuration, List<string> violations)
    {
        const string keyName = "Messaging:RabbitMq:ConnectionString";
        string? rawValue = configuration[keyName];
        if (string.IsNullOrWhiteSpace(rawValue))
            return;

        string trimmed = rawValue.Trim();
        if (!TryExtractUriUserInfo(trimmed, out string? username, out string? password) || password is null)
            return;

        bool isSamplePair =
            (string.Equals(username, "rabbitmq", StringComparison.Ordinal) &&
             string.Equals(password, "password", StringComparison.Ordinal)) ||
            (string.Equals(username, "guest", StringComparison.Ordinal) &&
             string.Equals(password, "guest", StringComparison.Ordinal)) ||
            string.Equals(password, "password", StringComparison.Ordinal);

        if (isSamplePair)
            violations.Add($"{keyName} (sample development credentials must be replaced)");
    }

    private static void ValidateKafkaCredentials(IConfiguration configuration, List<string> violations)
    {
        const string usernameKeyName = "Messaging:Kafka:Sasl:Username";
        const string passwordKeyName = "Messaging:Kafka:Sasl:Password";
        string? username = configuration[usernameKeyName];
        string? password = configuration[passwordKeyName];

        if (!string.IsNullOrWhiteSpace(password))
        {
            string trimmedPassword = password.Trim();
            if (string.Equals(trimmedPassword, SampleKafkaSaslPassword, StringComparison.Ordinal) ||
                string.Equals(trimmedPassword, "password", StringComparison.Ordinal))
            {
                violations.Add($"{passwordKeyName} (sample development SASL password must be replaced)");
            }

            return;
        }

        if (!string.IsNullOrWhiteSpace(username) &&
            string.Equals(username.Trim(), SampleKafkaSaslUsername, StringComparison.Ordinal))
        {
            violations.Add($"{passwordKeyName} (missing SASL password for {usernameKeyName})");
        }
    }

    private static bool TryCheckUriSegmentList(string segment, FrozenSet<string> disallowedPasswords)
    {
        if (segment.Contains("://", StringComparison.Ordinal))
        {
            string[] candidates = segment.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            foreach (string candidate in candidates)
            {
                if (TryExtractUriUserInfo(candidate, out _, out string? password) &&
                    password != null &&
                    disallowedPasswords.Contains(password))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool TryExtractUriUserInfo(
        string value,
        out string? username,
        out string? password)
    {
        username = null;
        password = null;

        int schemeSeparator = value.IndexOf("://", StringComparison.Ordinal);
        if (schemeSeparator <= 0)
            return false;

        ReadOnlySpan<char> afterScheme = value.AsSpan(schemeSeparator + 3);
        int authorityEnd = afterScheme.IndexOfAny('/', '?', '#');
        ReadOnlySpan<char> authority = authorityEnd >= 0 ? afterScheme[..authorityEnd] : afterScheme;

        int atIndex = authority.LastIndexOf('@');
        if (atIndex < 0)
            return false;

        ReadOnlySpan<char> userInfo = authority[..atIndex];
        int colonIndex = userInfo.IndexOf(':');
        if (colonIndex < 0)
        {
            username = Uri.UnescapeDataString(userInfo.ToString());
            return true;
        }

        username = Uri.UnescapeDataString(userInfo[..colonIndex].ToString());
        password = Uri.UnescapeDataString(userInfo[(colonIndex + 1)..].ToString());
        return true;
    }

    private static bool TryExtractDelimitedKeyValuePassword(
        string connectionString,
        char pairDelimiter,
        ReadOnlySpan<string> passwordKeys,
        out string? password)
    {
        password = null;
        bool found = false;
        int length = connectionString.Length;
        int i = 0;

        while (i < length)
        {
            while (i < length && (connectionString[i] == pairDelimiter || char.IsWhiteSpace(connectionString[i])))
                i++;

            if (i >= length)
                break;

            int keyStart = i;
            int equalsIndex = -1;
            while (i < length && connectionString[i] != pairDelimiter)
            {
                if (connectionString[i] == '=')
                {
                    equalsIndex = i;
                    break;
                }

                i++;
            }

            if (equalsIndex <= keyStart)
            {
                while (i < length && connectionString[i] != pairDelimiter)
                    i++;

                if (i < length && connectionString[i] == pairDelimiter)
                    i++;

                continue;
            }

            ReadOnlySpan<char> rawKey = connectionString.AsSpan(keyStart, equalsIndex - keyStart).Trim();
            i = equalsIndex + 1;

            while (i < length && char.IsWhiteSpace(connectionString[i]) && connectionString[i] != pairDelimiter)
                i++;

            string parsedValue;
            if (i < length && (connectionString[i] == '"' || connectionString[i] == '\''))
            {
                int valueStart = i;
                char quoteChar = connectionString[i];
                i++;
                bool closedQuote = false;
                var builder = new StringBuilder();
                while (i < length)
                {
                    char current = connectionString[i];
                    if (current == quoteChar)
                    {
                        if (i + 1 < length && connectionString[i + 1] == quoteChar)
                        {
                            builder.Append(quoteChar);
                            i += 2;
                            continue;
                        }

                        closedQuote = true;
                        i++;
                        break;
                    }

                    builder.Append(current);
                    i++;
                }

                if (closedQuote)
                {
                    while (i < length && connectionString[i] != pairDelimiter)
                        i++;

                    parsedValue = builder.ToString();
                }
                else
                {
                    i = valueStart;
                    while (i < length && connectionString[i] != pairDelimiter)
                        i++;

                    parsedValue = connectionString.AsSpan(valueStart, i - valueStart).Trim().ToString();
                }
            }
            else
            {
                int valueStart = i;
                while (i < length && connectionString[i] != pairDelimiter)
                    i++;

                parsedValue = connectionString.AsSpan(valueStart, i - valueStart).Trim().ToString();
            }

            if (i < length && connectionString[i] == pairDelimiter)
                i++;

            if (MatchesAnyKey(rawKey, passwordKeys))
            {
                password = parsedValue;
                found = true;
            }
        }

        return found;
    }

    private static bool MatchesAnyKey(ReadOnlySpan<char> key, ReadOnlySpan<string> candidates)
    {
        foreach (string candidate in candidates)
        {
            if (key.Equals(candidate.AsSpan(), StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }
}
