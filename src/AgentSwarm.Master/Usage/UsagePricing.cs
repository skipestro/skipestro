using AgentSwarm.Contracts;
using Microsoft.Extensions.Options;

namespace AgentSwarm.Master.Usage;

/// <summary>The price of a model's tokens, in US dollars per million tokens of each kind.</summary>
public sealed class ModelPrice
{
    /// <summary>Input tokens read afresh.</summary>
    public decimal Input { get; set; }

    /// <summary>Input tokens written to the prompt cache (its five-minute rate).</summary>
    public decimal CacheWrite { get; set; }

    /// <summary>Input tokens read from the prompt cache.</summary>
    public decimal CacheRead { get; set; }

    /// <summary>Output tokens.</summary>
    public decimal Output { get; set; }
}

/// <summary>
/// Reckons what a model response cost from <see cref="MasterOptions.Pricing"/>. A model is found by its
/// id, or else by the longest priced id it starts with, so that a dated or suffixed id finds its family.
/// </summary>
public sealed class UsagePricing(IOptions<MasterOptions> options)
{
    /// <summary>The cost in millionths of a dollar, or null for a model without a price.</summary>
    public long? CostMicroUsd(TaskUsage usage)
    {
        ArgumentNullException.ThrowIfNull(usage);
        if (PriceOf(usage.Model) is not { } price)
        {
            return null;
        }

        // A price per million tokens is the cost of one token in millionths of a dollar.
        var cost = (usage.InputTokens * price.Input)
            + (usage.CacheCreationTokens * price.CacheWrite)
            + (usage.CacheReadTokens * price.CacheRead)
            + (usage.OutputTokens * price.Output);
        return (long)decimal.Round(cost, MidpointRounding.AwayFromZero);
    }

    private ModelPrice? PriceOf(string? model)
    {
        if (string.IsNullOrEmpty(model))
        {
            return null;
        }

        var pricing = options.Value.Pricing;
        if (pricing.TryGetValue(model, out var exact))
        {
            return exact;
        }

        return pricing
            .Where(p => model.StartsWith(p.Key, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(p => p.Key.Length)
            .Select(p => p.Value)
            .FirstOrDefault();
    }
}
