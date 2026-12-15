using System.Net;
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

public partial class NetworkEndpointConfig
{
    internal void Validate(List<string> errors)
    {
        if(string.IsNullOrEmpty(Host))
            errors.Add("Host missing or empty");

        if(Port is <= 0 or > 65535)
            errors.Add($"Invalid port number '{Port}'");
    }
}

public partial class ApiConfig
{
    internal void Validate(List<string> errors)
    {
        if(!string.IsNullOrEmpty(ListenAddress) &&
           ListenAddress != "*" &&
           !IPAddress.TryParse(ListenAddress, out _))
        {
            errors.Add($"API: Invalid listenAddress '{ListenAddress}'");
        }

        if(Port is < 0 or > 65535)
            errors.Add($"API: Invalid port number '{Port}'");

        ValidateIpList(AdminIpWhitelist, "API: Invalid adminIpWhitelist address", errors);
        ValidateIpList(MetricsIpWhitelist, "API: Invalid metricsIpWhitelist address", errors);
    }

    private static void ValidateIpList(string[]? entries, string errorPrefix, List<string> errors)
    {
        if(entries == null)
            return;

        foreach(var entry in entries)
        {
            if(string.IsNullOrWhiteSpace(entry) || !IPAddress.TryParse(entry, out _))
                errors.Add($"{errorPrefix} '{entry}'");
        }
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
        if(Ports == null || Ports.Count == 0)
        {
            errors.Add("Pool: Stratum port config missing or empty");
        }
        else
        {
            foreach(var (port, endpoint) in Ports)
            {
                if(port is <= 0 or > 65535)
                    errors.Add($"Pool: Invalid stratum port number {port}");

                endpoint.Validate(errors);
            }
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

        if(RewardRecipients != null)
        {
            var totalPercent = 0m;
            foreach(var recipient in RewardRecipients)
            {
                if(recipient.Percentage < 0)
                    errors.Add($"Pool: Reward recipient '{recipient.Address}' has negative percentage {recipient.Percentage}");

                totalPercent += recipient.Percentage;
            }

            if(totalPercent > 100m)
                errors.Add($"Pool: Total reward recipient percentage ({totalPercent}%) exceeds 100%");
        }

        if(PaymentProcessing?.Enabled == true && PaymentProcessing.MinimumPayment <= 0)
            errors.Add("Pool: PaymentProcessing minimumPayment must be greater than 0 satoshis");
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

        if(Api is { Enabled: true })
            Api.Validate(errors);

        if(Pool == null)
            errors.Add("Pool configuration is missing");
        else
            Pool.Validate(errors);

        if(errors.Count > 0)
            throw new ConfigValidationException(errors);
    }
}
