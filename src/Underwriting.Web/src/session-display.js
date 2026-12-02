export function sessionDisplay(signedIn, sessionId, view = "selected") {
  if (!signedIn) {
    return { title: "Not signed in", detail: "Sign in to start or resume a conversation.", reference: "" };
  }
  if (!sessionId) {
    return {
      title: "New conversation",
      detail: "Your next question starts a new session.",
      reference: "",
    };
  }
  const views = {
    selected: ["Saved session selected", "History is not loaded. Resume to check access and expiry."],
    created: ["New conversation saved", "The first turn is shown below."],
    latest: ["Existing conversation", "Only the latest turn is shown. Resume to load the full history."],
    history: ["Saved conversation", "Saved history is loaded below."],
  };
  const [title, detail] = views[view] ?? views.selected;
  return { title, detail, reference: `App session: …${sessionId.slice(-8)}` };
}
