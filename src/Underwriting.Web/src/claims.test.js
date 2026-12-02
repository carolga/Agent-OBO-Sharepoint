import test from "node:test";
import assert from "node:assert/strict";
import { claimsFromChallenge } from "./claims.js";

test("decodes a claims challenge without losing base64 padding", () => {
  const claims = '{"access_token":{"acrs":{"value":"c1"}}}';
  const encoded = Buffer.from(claims).toString("base64");
  assert.equal(claimsFromChallenge(`Bearer error="insufficient_claims", claims="${encoded}"`), claims);
});

test("rejects missing, malformed, or unrelated challenges", () => {
  assert.equal(claimsFromChallenge(null), null);
  assert.equal(claimsFromChallenge('Bearer error="invalid_token", claims="e30="'), null);
  assert.equal(claimsFromChallenge('Bearer error="insufficient_claims", claims="e30="'), null);
  assert.equal(claimsFromChallenge('Bearer error="insufficient_claims", claims="!!"'), null);
});
