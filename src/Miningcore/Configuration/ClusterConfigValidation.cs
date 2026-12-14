using System.Security.Cryptography.X509Certificates;

namespace Miningcore.Configuration;

public class ConfigValidationException : Exception
{
    public ConfigValidationException(IReadOnlyList<string> errors)
        : base(string.Join("\n", errors))
    {
        Errors = errors;
    }

    public IReadOnlyList<string> Errors { get; }
}

public partial class ClusterLoggingConfig
{
}

public partial class VarDiffConfig
{
    internal void Validate(List<string> errors)
    {
        if(MaxDiff.HasValue && MaxDiff.Value < MinDiff)
            errors.Add("VarDiff: max value must be greater or equal min value");

        if(VariancePercent is < 1 or > 100)
            errors.Add("VarDiff: variancePercent must be a percentage between 1 and 100");

        if(TargetTime <= 0)
            errors.Add("VarDiff: targetTime invalid");

        if(RetargetTime <= 0)
            errors.Add("VarDiff: retargetTime invalid");
    }
}

public partial class PoolShareBasedBanningConfig
{
}

public partial class PoolPaymentProcessingConfig
{
}

public partial class ClusterPaymentProcessingConfig
{
}

public partial class PersistenceConfig
{
}

public partial class NetworkEndpointConfig
{
    internal void Validate(List<string> errors)
    {
        if(string.IsNullOrEmpty(Host))
            errors.Add("Host missing or empty");

        if(Port <= 0)
            errors.Add($"Invalid port number '{Port}'");
    }
}

public partial class AuthenticatedNetworkEndpointConfig
{
}

public partial class ApiConfig
{
    internal void Validate(List<string> errors)
    {
        if(string.IsNullOrEmpty(ListenAddress))
            errors.Add("API: listenAddress missing or empty");

        if(Port <= 0)
            errors.Add($"API: Invalid port number '{Port}'");
    }
}

public partial class PoolEndpoint
{
    internal void Validate(List<string> errors)
    {
        if(Difficulty <= 0)
            errors.Add("Pool Endpoint: Difficulty missing or invalid");

        if(Tls)
        {
            if(string.IsNullOrEmpty(TlsPfxFile))
            {
                errors.Add("Pool Endpoint: Tls enabled but TlsPfxFile not specified");
            }
            else if(!File.Exists(TlsPfxFile))
            {
                errors.Add($"Pool Endpoint: {TlsPfxFile} does not exist");
            }
            else
            {
                try
                {
                    using var tlsCert = X509CertificateLoader.LoadPkcs12FromFile(TlsPfxFile, TlsPfxPassword);
                    if(!tlsCert.HasPrivateKey)
                        errors.Add($"Pool Endpoint: {TlsPfxFile} is not valid or does not include the private key and cannot be used");
                }
                catch
                {
                    errors.Add($"Pool Endpoint: {TlsPfxFile} is not valid or does not include the private key and cannot be used");
                }
            }
        }

        VarDiff?.Validate(errors);
    }
}

public partial class PoolConfig
{
    internal void Validate(List<string> errors)
    {
        if(string.IsNullOrEmpty(Id))
            errors.Add("Pool: id missing or empty");

        if(Coin == null)
            errors.Add("Pool: Coin config missing or empty");

        if(Ports == null || Ports.Count == 0)
        {
            errors.Add("Pool: Stratum port config missing or empty");
        }
        else
        {
            var invalidPort = Ports.Keys.FirstOrDefault(port => port < 0);
            if(invalidPort < 0)
                errors.Add($"Pool: Invalid stratum port number {invalidPort}");

            foreach(var endpoint in Ports.Values)
                endpoint.Validate(errors);
        }

        if(string.IsNullOrEmpty(Address))
            errors.Add("Pool: Wallet address missing or empty");

        if(Daemons == null || Daemons.Length == 0)
        {
            errors.Add("Pool: Daemons missing or empty");
        }
        else
        {
            foreach(var daemon in Daemons)
                daemon.Validate(errors);
        }
    }
}

public partial class ClusterConfig
{
    public void Validate()
    {
        var errors = new List<string>();

        if(PaymentProcessing == null)
            errors.Add("PaymentProcessing configuration is required");

        if(PaymentProcessing?.Enabled == true && Persistence == null)
            errors.Add("Persistence configuration is required when payment processing is enabled");

        if(InstanceId is 0)
            errors.Add("instanceId must either be omitted or be non-zero");

        if(Pools == null || Pools.Length == 0)
        {
            errors.Add("Pools configuration is missing or empty");
        }
        else
        {
            var duplicatePool = Pools.GroupBy(x => x.Id).FirstOrDefault(g => g.Count() > 1);
            if(duplicatePool != null)
                errors.Add($"Duplicate pool id '{duplicatePool.Key}'");

            var duplicatePort = Pools
                .Where(x => x.Ports?.Any() == true)
                .SelectMany(x => x.Ports.Keys)
                .GroupBy(x => x)
                .FirstOrDefault(g => g.Count() > 1);

            if(duplicatePort != null)
                errors.Add($"Stratum port {duplicatePort.Key} assigned multiple times");

            foreach(var pool in Pools)
                pool.Validate(errors);
        }

        if(errors.Count > 0)
            throw new ConfigValidationException(errors);
    }
}
