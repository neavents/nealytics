namespace Nealytics.ClickHouse;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

public readonly record struct ClickHouseEndpoint(string Host, int Port);

public sealed class ClickHouseConnectionStringBuilder
{
    private const int DefaultPlainPort = 9000;
    private const int DefaultTlsPort = 9440;

    private string _host = "127.0.0.1";
    private int? _port;
    private string _database = "default";
    private string _user = "default";
    private string _password = string.Empty;
    private bool _compress = true;
    private ClickHouseCompressionMethod? _compressionMethod;
    private bool _tls;
    private string? _tlsServerName;
    private string? _tlsCaFile;
    private TimeSpan _connectTimeout = TimeSpan.FromSeconds(10);
    private TimeSpan _commandTimeout = TimeSpan.FromSeconds(30);
    private TimeSpan _readWriteTimeout = TimeSpan.FromSeconds(30);
    private int _bufferSize = 65_536;
    private string _quotaKey = string.Empty;
    private int _zstdCompressionLevel = 1;
    private bool _allowInvalidServerCertificate;

    public ClickHouseConnectionStringBuilder()
    {
    }

    public ClickHouseConnectionStringBuilder(string? connectionString)
    {
        if (!string.IsNullOrWhiteSpace(connectionString))
        {
            Parse(connectionString);
        }
    }

    public string Host
    {
        get => _host;
        set => _host = string.IsNullOrWhiteSpace(value) ? "127.0.0.1" : value.Trim();
    }

    public int Port
    {
        get => _port ?? (_tls ? DefaultTlsPort : DefaultPlainPort);
        set
        {
            if (value is < 1 or > 65_535)
            {
                throw new ArgumentOutOfRangeException(nameof(value), "Port must be between 1 and 65535.");
            }
            _port = value;
        }
    }

    public string Database
    {
        get => _database;
        set => _database = string.IsNullOrWhiteSpace(value) ? "default" : value.Trim();
    }

    public string User
    {
        get => _user;
        set => _user = string.IsNullOrWhiteSpace(value) ? "default" : value.Trim();
    }

    public string Password
    {
        get => _password;
        set => _password = value ?? string.Empty;
    }

    public bool Compress
    {
        get => _compress;
        set => _compress = value;
    }

    public ClickHouseCompressionMethod CompressionMethod
    {
        get
        {
            if (!_compress)
            {
                return ClickHouseCompressionMethod.None;
            }
            return _compressionMethod ?? ClickHouseCompressionMethod.Lz4;
        }
        set
        {
            _compressionMethod = value;
            _compress = value != ClickHouseCompressionMethod.None;
        }
    }

    public bool Tls
    {
        get => _tls;
        set => _tls = value;
    }

    public string? TlsServerName
    {
        get => _tlsServerName;
        set => _tlsServerName = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    public string? TlsCaFile
    {
        get => _tlsCaFile;
        set => _tlsCaFile = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    public bool AllowInvalidServerCertificate
    {
        get => _allowInvalidServerCertificate;
        set => _allowInvalidServerCertificate = value;
    }

    public TimeSpan ConnectTimeout
    {
        get => _connectTimeout;
        set
        {
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(value.Ticks, 0L);
            _connectTimeout = value;
        }
    }

    public TimeSpan CommandTimeout
    {
        get => _commandTimeout;
        set
        {
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(value.Ticks, 0L);
            _commandTimeout = value;
        }
    }

    public TimeSpan ReadWriteTimeout
    {
        get => _readWriteTimeout;
        set
        {
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(value.Ticks, 0L);
            _readWriteTimeout = value;
        }
    }

    public int BufferSize
    {
        get => _bufferSize;
        set
        {
            if (value is < 4_096 or > 4_194_304)
            {
                throw new ArgumentOutOfRangeException(nameof(value), "BufferSize must be between 4096 and 4194304.");
            }
            _bufferSize = value;
        }
    }

    public string QuotaKey
    {
        get => _quotaKey;
        set => _quotaKey = value ?? string.Empty;
    }

    public int ZstdCompressionLevel
    {
        get => _zstdCompressionLevel;
        set
        {
            if (value is < 1 or > 22)
            {
                throw new ArgumentOutOfRangeException(nameof(value));
            }
            _zstdCompressionLevel = value;
        }
    }

    public IReadOnlyList<ClickHouseEndpoint> ResolveEndpoints()
    {
        int defaultPort = Port;
        string[] rawHosts = _host.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (rawHosts.Length == 0)
        {
            return [new ClickHouseEndpoint("127.0.0.1", defaultPort)];
        }

        List<ClickHouseEndpoint> endpoints = new(rawHosts.Length);
        foreach (string entry in rawHosts)
        {
            endpoints.Add(ParseEndpoint(entry, defaultPort));
        }
        return endpoints;
    }

    private static ClickHouseEndpoint ParseEndpoint(string entry, int defaultPort)
    {
        if (entry.StartsWith('['))
        {
            int closeBracket = entry.IndexOf(']');
            if (closeBracket <= 1)
            {
                throw new FormatException($"Invalid IPv6 ClickHouse host entry '{entry}'.");
            }
            string ipv6Host = entry.Substring(1, closeBracket - 1);
            if (closeBracket + 1 < entry.Length)
            {
                if (entry[closeBracket + 1] != ':')
                {
                    throw new FormatException($"Invalid ClickHouse host entry '{entry}'.");
                }
                int explicitPort = ParsePort(entry.AsSpan(closeBracket + 2), entry);
                return new ClickHouseEndpoint(ipv6Host, explicitPort);
            }
            return new ClickHouseEndpoint(ipv6Host, defaultPort);
        }

        int colon = entry.LastIndexOf(':');
        if (colon > 0 && entry.IndexOf(':') == colon)
        {
            string host = entry.Substring(0, colon).Trim();
            int explicitPort = ParsePort(entry.AsSpan(colon + 1), entry);
            return new ClickHouseEndpoint(host, explicitPort);
        }

        return new ClickHouseEndpoint(entry, defaultPort);
    }

    private static int ParsePort(ReadOnlySpan<char> value, string fullEntry)
    {
        if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int port)
            || port is < 1 or > 65_535)
        {
            throw new FormatException($"Invalid port in ClickHouse host entry '{fullEntry}'.");
        }
        return port;
    }

    private void Parse(string connectionString)
    {
        string[] segments = connectionString.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (string segment in segments)
        {
            int equalsIndex = segment.IndexOf('=');
            if (equalsIndex <= 0)
            {
                throw new FormatException($"Format of the initialization string does not conform to specification: invalid ClickHouse connection string segment '{segment}'.");
            }

            string rawKey = segment.Substring(0, equalsIndex).Trim();
            string rawValue = segment.Substring(equalsIndex + 1).Trim();
            ApplySetting(rawKey, rawValue);
        }
    }

    private void ApplySetting(string key, string value)
    {
        switch (key.ToLowerInvariant())
        {
            case "host":
            case "hosts":
            case "server":
            case "data source":
                Host = value;
                break;
            case "port":
                if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int port))
                {
                    Port = port;
                }
                else
                {
                    throw new FormatException($"Invalid ClickHouse port '{value}'.");
                }
                break;
            case "database":
            case "initial catalog":
                Database = value;
                break;
            case "user":
            case "user id":
            case "uid":
            case "username":
                User = value;
                break;
            case "password":
            case "pwd":
                Password = value;
                break;
            case "compress":
                if (bool.TryParse(value, out bool compressFlag))
                {
                    Compress = compressFlag;
                }
                else
                {
                    throw new FormatException($"Invalid ClickHouse Compress flag '{value}'.");
                }
                break;
            case "compression":
            case "compressionmethod":
            case "compression method":
                CompressionMethod = ParseCompressionMethod(value);
                break;
            case "tls":
            case "ssl":
            case "secure":
                if (bool.TryParse(value, out bool tlsFlag))
                {
                    Tls = tlsFlag;
                }
                else
                {
                    throw new FormatException($"Invalid ClickHouse TLS flag '{value}'.");
                }
                break;
            case "sslmode":
            case "ssl mode":
                Tls = ParseSslMode(value);
                break;
            case "tlsservername":
            case "tls server name":
                TlsServerName = value;
                break;
            case "tlscafile":
            case "tls ca file":
            case "rootcertificate":
                TlsCaFile = value;
                break;
            case "allowinvalidservercertificate":
                if (bool.TryParse(value, out bool allowInvalid))
                {
                    AllowInvalidServerCertificate = allowInvalid;
                }
                else
                {
                    throw new FormatException($"Invalid ClickHouse AllowInvalidServerCertificate flag '{value}'.");
                }
                break;
            case "connecttimeout":
            case "connect timeout":
            case "connectiontimeout":
            case "connection timeout":
                ConnectTimeout = ParseTimeout(value, key);
                break;
            case "commandtimeout":
            case "command timeout":
                CommandTimeout = ParseTimeout(value, key);
                break;
            case "readwritetimeout":
            case "readwrite timeout":
                ReadWriteTimeout = ParseTimeout(value, key);
                break;
            case "buffersize":
            case "buffer size":
                if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int bufferBytes))
                {
                    throw new FormatException($"Invalid ClickHouse BufferSize '{value}'.");
                }
                BufferSize = bufferBytes;
                break;
            case "quotakey":
            case "quota key":
                QuotaKey = value;
                break;
            case "zstdcompressionlevel":
                if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int level))
                {
                    throw new FormatException($"Invalid ZstdCompressionLevel '{value}'.");
                }
                ZstdCompressionLevel = level;
                break;
            default:
                throw new ArgumentException($"Unsupported ClickHouse connection string key '{key}'.", nameof(key));
        }
    }

    private static ClickHouseCompressionMethod ParseCompressionMethod(string value) =>
        value.Trim().ToLowerInvariant() switch
        {
            "none" or "off" or "false" => ClickHouseCompressionMethod.None,
            "lz4" or "true" => ClickHouseCompressionMethod.Lz4,
            "zstd" => ClickHouseCompressionMethod.Zstd,
            _ => throw new FormatException($"Unsupported ClickHouse compression method '{value}'."),
        };

    private static bool ParseSslMode(string value) =>
        value.Trim().ToLowerInvariant() switch
        {
            "none" or "disable" => false,
            "require" or "verifyca" or "verifyfull" or "verify-full" => true,
            _ => throw new FormatException($"Unsupported ClickHouse SslMode '{value}'."),
        };

    private static TimeSpan ParseTimeout(string value, string key)
    {
        if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int seconds) || seconds <= 0)
        {
            throw new FormatException($"Invalid ClickHouse timeout '{value}' for '{key}'.");
        }
        return TimeSpan.FromSeconds(seconds);
    }

    public string ConnectionString => ToString();

    public override string ToString()
    {
        StringBuilder sb = new(160);
        sb.Append("Host=").Append(_host)
            .Append(";Port=").Append(Port.ToString(CultureInfo.InvariantCulture))
            .Append(";Database=").Append(_database)
            .Append(";User=").Append(_user)
            .Append(";Password=").Append(_password)
            .Append(";Compress=").Append(_compress ? "true" : "false")
            .Append(";CompressionMethod=").Append(CompressionMethod.ToString().ToLowerInvariant())
            .Append(";Tls=").Append(_tls ? "true" : "false")
            .Append(";ConnectTimeout=").Append(((int)_connectTimeout.TotalSeconds).ToString(CultureInfo.InvariantCulture))
            .Append(";CommandTimeout=").Append(((int)_commandTimeout.TotalSeconds).ToString(CultureInfo.InvariantCulture))
            .Append(";BufferSize=").Append(_bufferSize.ToString(CultureInfo.InvariantCulture));
        if (!string.IsNullOrEmpty(_quotaKey))
        {
            sb.Append(";QuotaKey=").Append(_quotaKey);
        }
        if (_tlsServerName is not null)
        {
            sb.Append(";TlsServerName=").Append(_tlsServerName);
        }
        if (_tlsCaFile is not null)
        {
            sb.Append(";TlsCaFile=").Append(_tlsCaFile);
        }
        if (_allowInvalidServerCertificate)
        {
            sb.Append(";AllowInvalidServerCertificate=true");
        }
        if (_readWriteTimeout != TimeSpan.FromSeconds(30))
        {
            sb.Append(";ReadWriteTimeout=").Append(((int)_readWriteTimeout.TotalSeconds).ToString(CultureInfo.InvariantCulture));
        }
        if (_zstdCompressionLevel != 1)
        {
            sb.Append(";ZstdCompressionLevel=").Append(_zstdCompressionLevel.ToString(CultureInfo.InvariantCulture));
        }
        return sb.ToString();
    }
}
