using Microsoft.Extensions.Options;

namespace OpenConnect.Persistence.EFCore.Configuration;

/// <summary>Configures the opt-in EF Core expired privacy token purge hosted service.</summary>
public sealed class PrivacyTokenPurgeOptions
{
    /// <summary>Gets or sets how often the purge service runs. Must be positive; defaults to 5 minutes.</summary>
    public TimeSpan Interval { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>Gets or sets the maximum number of expired rows deleted per database transaction batch. Must be between 1 and 5000; defaults to 500.</summary>
    public int BatchSize { get; set; } = 500;

    /// <summary>Gets or sets the maximum number of batches executed per scheduled sweep. Must be positive; defaults to 20.</summary>
    public int MaxBatchesPerSweep { get; set; } = 20;
}

internal sealed class PrivacyTokenPurgeOptionsValidator : IValidateOptions<PrivacyTokenPurgeOptions>
{
    public ValidateOptionsResult Validate(string? name, PrivacyTokenPurgeOptions options)
    {
        if (options is null)
            return ValidateOptionsResult.Fail("PrivacyTokenPurgeOptions is required.");
        if (options.Interval <= TimeSpan.Zero)
            return ValidateOptionsResult.Fail("PrivacyTokenPurgeOptions.Interval must be positive.");
        if (options.BatchSize is <= 0 or > 5000)
            return ValidateOptionsResult.Fail("PrivacyTokenPurgeOptions.BatchSize must be between 1 and 5000.");
        if (options.MaxBatchesPerSweep <= 0)
            return ValidateOptionsResult.Fail("PrivacyTokenPurgeOptions.MaxBatchesPerSweep must be positive.");
        return ValidateOptionsResult.Success;
    }
}
