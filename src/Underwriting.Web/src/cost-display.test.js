import { test } from "node:test";
import { strict as assert } from "node:assert";
import { conversationCostLabel, formatUsd, modelLabel, requestCostLabel, tokenCostRows } from "./cost-display.js";

test("formats model costs without treating missing data as free", () => {
  assert.equal(formatUsd(0.00483175), "$0.004832");
  assert.equal(formatUsd(0.0000001), "<$0.000001");
  assert.equal(formatUsd(null), null);
  assert.equal(requestCostLabel(null), "Unavailable");
  assert.equal(requestCostLabel({ currency: "EUR", estimatedUsd: 1 }), "Unavailable");
});

test("labels missing models and partial conversation estimates", () => {
  assert.equal(modelLabel(null), "Not recorded");
  assert.equal(modelLabel([{ model: "gpt-5-2" }, { model: "gpt-5-2" }, {}]), "gpt-5-2, Not reported");
  assert.equal(conversationCostLabel({ knownUsd: 0.01, unpricedTurns: 0 }), "$0.010000");
  assert.equal(conversationCostLabel({ knownUsd: 0.01, unpricedTurns: 1 }), "Partial: $0.010000 + 1 unpriced turn");
  assert.equal(conversationCostLabel({ knownUsd: null, unpricedTurns: 2 }), "Unavailable (2 unpriced turns)");
});

test("shows token and cost categories without double-counting cached input", () => {
  const calls = [
    { inputTokens: 1000, cachedInputTokens: 400, outputTokens: 200 },
    { inputTokens: 2000, cachedInputTokens: 500, outputTokens: 300 },
  ];
  const breakdown = {
    uncachedInput: { tokens: 2100, estimatedUsd: 0.0040425 },
    cachedInput: { tokens: 900, estimatedUsd: 0.00017325 },
    output: { tokens: 500, estimatedUsd: 0.0077 },
  };
  assert.deepEqual(tokenCostRows(breakdown, calls), [
    { label: "Uncached input", tokens: (2100).toLocaleString(), cost: "$0.004043" },
    { label: "Cached input", tokens: "900", cost: "$0.000173" },
    { label: "Output", tokens: "500", cost: "$0.007700" },
  ]);
  assert.deepEqual(tokenCostRows(null, calls).map(row => [row.tokens, row.cost]),
    [[(2100).toLocaleString(), "Unavailable"], ["900", "Unavailable"], ["500", "Unavailable"]]);
  assert.deepEqual(tokenCostRows(null, [{ inputTokens: 3, cachedInputTokens: 4, outputTokens: 2 }])
    .map(row => row.tokens), ["Unavailable", "Unavailable", "2"]);
  assert.deepEqual(tokenCostRows(null, null).map(row => row.tokens),
    ["Unavailable", "Unavailable", "Unavailable"]);
});
