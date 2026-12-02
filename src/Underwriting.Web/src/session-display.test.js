import { test } from "node:test";
import { strict as assert } from "node:assert";
import { sessionDisplay } from "./session-display.js";

test("distinguishes new, selected, latest and resumed history", () => {
  assert.equal(sessionDisplay(false, null).title, "Not signed in");
  assert.equal(sessionDisplay(true, null).title, "New conversation");
  const id = "0123456789abcdef0123456789abcdef";
  assert.equal(sessionDisplay(true, id).title, "Saved session selected");
  assert.match(sessionDisplay(true, id).detail, /not loaded/);
  assert.equal(sessionDisplay(true, id, "created").title, "New conversation saved");
  assert.match(sessionDisplay(true, id, "latest").detail, /Only the latest turn/);
  assert.match(sessionDisplay(true, id, "history").detail, /history is loaded/);
  assert.equal(sessionDisplay(true, id).reference, "App session: …89abcdef");
});
