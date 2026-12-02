const dollars = new Intl.NumberFormat("en-US", {
  style: "currency",
  currency: "USD",
  minimumFractionDigits: 6,
  maximumFractionDigits: 6,
});

export function formatUsd(value) {
  if (typeof value !== "number" || !Number.isFinite(value) || value < 0) return null;
  if (value > 0 && value < 0.0000005) return "<$0.000001";
  return dollars.format(value);
}

export function modelLabel(calls) {
  if (!Array.isArray(calls) || !calls.length) return "Not recorded";
  const names = new Set();
  for (const call of calls) {
    names.add(typeof call?.model === "string" && call.model ? call.model : "Not reported");
  }
  return [...names].join(", ");
}

export function requestCostLabel(cost) {
  return cost?.currency === "USD" ? formatUsd(cost.estimatedUsd) ?? "Unavailable" : "Unavailable";
}

export function conversationCostLabel(summary) {
  if (!summary || !Number.isInteger(summary.unpricedTurns) || summary.unpricedTurns < 0)
    return "Unavailable";
  const known = formatUsd(summary.knownUsd);
  if (!summary.unpricedTurns) return known ?? "Unavailable";
  const missing = `${summary.unpricedTurns} unpriced ${summary.unpricedTurns === 1 ? "turn" : "turns"}`;
  return known ? `Partial: ${known} + ${missing}` : `Unavailable (${missing})`;
}

const validCount = value => Number.isSafeInteger(value) && value >= 0;

export function tokenCostRows(breakdown, calls) {
  const validCalls = Array.isArray(calls) && calls.length > 0;
  const validInput = call => validCount(call?.inputTokens) && validCount(call?.cachedInputTokens) &&
    call.cachedInputTokens <= call.inputTokens;
  const sum = (valid, value) => validCalls && calls.every(valid)
    ? calls.reduce((total, call) => total + value(call), 0)
    : null;
  const counts = {
    uncachedInput: sum(validInput, call => call.inputTokens - call.cachedInputTokens),
    cachedInput: sum(validInput, call => call.cachedInputTokens),
    output: sum(call => validCount(call?.outputTokens), call => call.outputTokens),
  };
  return [
    ["Uncached input", "uncachedInput"],
    ["Cached input", "cachedInput"],
    ["Output", "output"],
  ].map(([label, key]) => {
    const component = breakdown?.[key];
    const tokens = validCount(component?.tokens) ? component.tokens : counts[key];
    return {
      label,
      tokens: validCount(tokens) ? tokens.toLocaleString() : "Unavailable",
      cost: formatUsd(component?.estimatedUsd) ?? "Unavailable",
    };
  });
}
