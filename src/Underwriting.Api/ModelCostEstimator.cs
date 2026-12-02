using Underwriting.Contracts;

namespace Underwriting.Api;

public sealed record ModelCostEstimate(
    decimal EstimatedUsd, string Currency, string RateCard, string RatesCheckedAt,
    TokenCostBreakdown? Breakdown = null);

public sealed record TokenCost(long Tokens, decimal EstimatedUsd);
public sealed record TokenCostBreakdown(TokenCost UncachedInput, TokenCost CachedInput, TokenCost Output);
public sealed record ConversationCost(
    decimal? KnownUsd, int UnpricedTurns, TokenCostBreakdown? Breakdown = null,
    int BreakdownUnavailableTurns = 0);

public static class ModelCostEstimator
{
    public static ModelCostEstimate? Estimate(IReadOnlyList<ModelCallUsage>? calls)
    {
        if (calls is null || calls.Count == 0)
            return null;

        long uncachedTokens = 0, cachedTokens = 0, outputTokens = 0;
        foreach (var call in calls)
        {
            if (call.Model is not ("gpt-5-2" or "gpt-5.2" or "gpt-5.2-2025-12-11") ||
                !call.StandardTier || call.InputTokens is not >= 0 ||
                call.CachedInputTokens is not >= 0 || call.OutputTokens is not >= 0 ||
                call.InputTokens > int.MaxValue || call.CachedInputTokens > int.MaxValue ||
                call.OutputTokens > int.MaxValue || call.CachedInputTokens > call.InputTokens)
                return null;
            uncachedTokens += call.InputTokens.Value - call.CachedInputTokens.Value;
            cachedTokens += call.CachedInputTokens.Value;
            outputTokens += call.OutputTokens.Value;
        }
        var breakdown = new TokenCostBreakdown(
            new TokenCost(uncachedTokens, uncachedTokens * 1.925m / 1_000_000m),
            new TokenCost(cachedTokens, cachedTokens * 0.1925m / 1_000_000m),
            new TokenCost(outputTokens, outputTokens * 15.4m / 1_000_000m));
        return new ModelCostEstimate(
            breakdown.UncachedInput.EstimatedUsd + breakdown.CachedInput.EstimatedUsd + breakdown.Output.EstimatedUsd,
            "USD", "GPT-5.2 Data Zone Standard", "2026-12-02", breakdown);
    }

    public static ModelCostEstimate? RestoreBreakdown(
        ModelCostEstimate? saved, IReadOnlyList<ModelCallUsage>? calls)
    {
        if (saved is null || saved.Breakdown is not null)
            return saved;
        var calculated = Estimate(calls);
        return calculated is not null && saved.EstimatedUsd == calculated.EstimatedUsd &&
            saved.Currency == calculated.Currency && saved.RateCard == calculated.RateCard &&
            saved.RatesCheckedAt == calculated.RatesCheckedAt
            ? saved with { Breakdown = calculated.Breakdown }
            : saved;
    }

    public static ConversationCost Summarize(IEnumerable<ModelCostEstimate?> costs)
    {
        decimal total = 0;
        var known = 0;
        var unpriced = 0;
        var missingBreakdown = 0;
        var brokenDown = 0;
        long uncachedTokens = 0, cachedTokens = 0, outputTokens = 0;
        decimal uncachedCost = 0, cachedCost = 0, outputCost = 0;
        foreach (var cost in costs)
        {
            if (cost is null || cost.Currency != "USD" || cost.EstimatedUsd < 0)
            {
                unpriced++;
                missingBreakdown++;
            }
            else
            {
                total += cost.EstimatedUsd;
                known++;
                var breakdown = cost.Breakdown;
                if (breakdown?.UncachedInput is not { Tokens: >= 0, EstimatedUsd: >= 0 } uncached ||
                    breakdown.CachedInput is not { Tokens: >= 0, EstimatedUsd: >= 0 } cached ||
                    breakdown.Output is not { Tokens: >= 0, EstimatedUsd: >= 0 } output ||
                    uncached.EstimatedUsd + cached.EstimatedUsd + output.EstimatedUsd != cost.EstimatedUsd)
                {
                    missingBreakdown++;
                    continue;
                }
                uncachedTokens += uncached.Tokens;
                cachedTokens += cached.Tokens;
                outputTokens += output.Tokens;
                uncachedCost += uncached.EstimatedUsd;
                cachedCost += cached.EstimatedUsd;
                outputCost += output.EstimatedUsd;
                brokenDown++;
            }
        }
        var combined = brokenDown == 0 ? null : new TokenCostBreakdown(
            new TokenCost(uncachedTokens, uncachedCost),
            new TokenCost(cachedTokens, cachedCost),
            new TokenCost(outputTokens, outputCost));
        return new ConversationCost(known == 0 ? null : total, unpriced, combined, missingBreakdown);
    }
}
