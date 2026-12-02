import { InteractionRequiredAuthError, PublicClientApplication } from "@azure/msal-browser";
import { claimsFromChallenge } from "./claims.js";
import { conversationCostLabel, modelLabel, requestCostLabel, tokenCostRows } from "./cost-display.js";
import { sessionDisplay } from "./session-display.js";
import "./style.css";

const { VITE_TENANT_ID: tenantId, VITE_BROWSER_CLIENT_ID: browserClientId, VITE_API_SCOPE: scope } =
  import.meta.env;
if (!tenantId || !browserClientId || !scope) {
  throw new Error("Set VITE_TENANT_ID, VITE_BROWSER_CLIENT_ID, and VITE_API_SCOPE before building the UI.");
}
const msal = new PublicClientApplication({
  auth: {
    clientId: browserClientId,
    authority: `https://login.microsoftonline.com/${tenantId}`,
    redirectUri: new URL("/auth/callback", window.location.origin).href,
    clientCapabilities: ["CP1"],
  },
  cache: { cacheLocation: "sessionStorage" },
});
const identity = document.querySelector("#identity");
const signInButton = document.querySelector("#sign-in");
const status = document.querySelector("#status");
const requestWait = document.querySelector("#request-wait");
const results = document.querySelector("#results");
const searchButton = document.querySelector("#search");
const challengeButton = document.querySelector("#challenge");
const queryInput = document.querySelector("#query");
const agentInput = document.querySelector("#agent");
const transcript = document.querySelector("#transcript");
const questionInput = document.querySelector("#question");
const chatEmpty = document.querySelector("#chat-empty");
const chatWait = document.querySelector("#chat-wait");
const chatWaitTitle = document.querySelector("#chat-wait-title");
const chatWaitDetail = document.querySelector("#chat-wait-detail");
const conversationCost = document.querySelector("#conversation-cost");
const conversationCostValue = document.querySelector("#conversation-cost-value");
const conversationBreakdown = document.querySelector("#conversation-breakdown");
const activity = document.querySelector("#activity");
const activityEmpty = document.querySelector("#activity-empty");
const sessionTitle = document.querySelector("#session-title");
const sessionDetail = document.querySelector("#session-detail");
const sessionReference = document.querySelector("#session-reference");
const browseSessionsButton = document.querySelector("#browse-sessions");
const sessionList = document.querySelector("#session-list");
const chatButtons = ["send-chat", "resume-session", "new-session", "delete-session"]
  .map(id => document.getElementById(id));
const dateTime = new Intl.DateTimeFormat(undefined, { dateStyle: "medium", timeStyle: "medium" });
const agentLabel = agent => agent === "hosted" ? "Hosted agent" : "Prompt agent";
const chatActionLabel = { send: "Question", resume: "Resume session", delete: "Delete session" };
const countLabel = (count, label) => `${count} ${label}${count === 1 ? "" : "s"}`;
let challenge = null;
let pendingQuery = null;
let pendingChat = null;
let generation = 0;

function timeElement(date) {
  const time = document.createElement("time");
  time.dateTime = date.toISOString();
  time.textContent = dateTime.format(date);
  return time;
}

function recordRequest(label, response, started, detail) {
  const item = document.createElement("li");
  item.className = "activity-item";
  const title = document.createElement("strong");
  title.textContent = label;
  const summary = document.createElement("p");
  const elapsed = Math.round(performance.now() - started);
  summary.textContent = `HTTP ${response.status} · ${elapsed.toLocaleString()} ms${detail ? ` · ${detail}` : ""}`;
  item.append(title, timeElement(new Date()), summary);
  const correlation = response.headers.get("x-correlation-id");
  if (correlation) {
    const reference = document.createElement("p");
    const code = document.createElement("code");
    code.textContent = correlation;
    reference.append("Correlation ID: ", code);
    item.append(reference);
  }
  activity.prepend(item);
  if (activity.childElementCount > 12) activity.lastElementChild.remove();
  activityEmpty.hidden = true;
}

function clearTranscript() {
  transcript.replaceChildren();
  chatEmpty.hidden = false;
}

function showChatWait({ action, agent }, signingIn = false) {
  const messages = {
    send: [`${agentLabel(agent)} is preparing a response`, "Checking access and preparing your answer. This may take a minute."],
    resume: ["Loading your saved conversation", "Checking access to its sources."],
    delete: ["Deleting your saved conversation", "Please wait a moment."],
  };
  const [title, detail] = messages[action];
  chatWaitTitle.textContent = title;
  chatWaitDetail.textContent = signingIn ? "Complete additional sign-in to continue." : detail;
  chatWait.hidden = false;
  chatEmpty.hidden = true;
  status.textContent = `${title}. ${chatWaitDetail.textContent}`;
}

function hideChatWait() {
  chatWait.hidden = true;
  if (!transcript.childElementCount) chatEmpty.hidden = false;
}

function renderTokenBreakdown(title, breakdown, calls) {
  const table = document.createElement("table");
  table.className = "token-breakdown";
  const caption = document.createElement("caption");
  caption.textContent = title;
  const head = document.createElement("thead");
  const heading = document.createElement("tr");
  for (const label of ["Token type", "Tokens", "Est. cost"]) {
    const cell = document.createElement("th");
    cell.scope = "col";
    cell.textContent = label;
    heading.append(cell);
  }
  head.append(heading);
  const body = document.createElement("tbody");
  for (const row of tokenCostRows(breakdown, calls)) {
    const line = document.createElement("tr");
    const label = document.createElement("th");
    label.scope = "row";
    label.textContent = row.label;
    const tokens = document.createElement("td");
    tokens.textContent = row.tokens;
    const cost = document.createElement("td");
    cost.textContent = row.cost;
    line.append(label, tokens, cost);
    body.append(line);
  }
  table.append(caption, head, body);
  return table;
}

function showConversationCost(summary) {
  conversationCostValue.textContent = conversationCostLabel(summary);
  conversationBreakdown.replaceChildren(
    renderTokenBreakdown("Conversation token breakdown", summary?.breakdown));
  if (Number.isInteger(summary?.breakdownUnavailableTurns) && summary.breakdownUnavailableTurns > 0) {
    const note = document.createElement("p");
    note.textContent = `Partial breakdown: ${countLabel(summary.breakdownUnavailableTurns, "turn")} unavailable.`;
    conversationBreakdown.append(note);
  }
  conversationCost.hidden = false;
}

function refreshControls(account, busy = false) {
  requestWait.hidden = !busy;
  const disabled = !account || busy;
  searchButton.disabled = disabled;
  agentInput.disabled = disabled;
  questionInput.disabled = disabled;
  queryInput.disabled = disabled;
  browseSessionsButton.disabled = disabled;
  for (const button of sessionList.querySelectorAll("button")) button.disabled = disabled;
  const hasSaved = account && sessionStorage.getItem(sessionKey(account, agentInput.value));
  for (const button of chatButtons) {
    const needsSession = button.id === "resume-session" || button.id === "delete-session";
    button.disabled = disabled || (needsSession && !hasSaved);
  }
}

function setAccount(account) {
  generation++;
  msal.setActiveAccount(account);
  identity.textContent = account ? `Signed in: ${account.username}` : "Not signed in";
  results.replaceChildren();
  activity.replaceChildren();
  sessionList.replaceChildren();
  activityEmpty.hidden = false;
  challenge = null;
  pendingQuery = null;
  pendingChat = null;
  clearTranscript();
  hideChatWait();
  conversationCost.hidden = true;
  questionInput.value = "";
  queryInput.value = "";
  status.textContent = "";
  chatEmpty.querySelector("p").textContent = account
    ? "Choose an agent and ask a question, or resume a saved session."
    : "Sign in to ask a question or resume a saved session.";
  refreshControls(account);
  updateSessionDisplay(account);
  challengeButton.hidden = true;
  challengeButton.disabled = false;
}

function sourceLink(source) {
  if (!URL.canParse(source.url)) return null;
  const url = new URL(source.url);
  if (url.protocol !== "https:" || !url.hostname.endsWith(".sharepoint.com")) return null;
  const link = document.createElement("a");
  link.href = url.href;
  link.target = "_blank";
  link.rel = "noopener noreferrer";
  link.textContent = source.title;
  return link;
}

function renderResults(items) {
  results.replaceChildren();
  if (!items.length) {
    status.textContent = "No authorized matching documents were found. Search indexing can lag.";
    return;
  }
  status.textContent = `${countLabel(items.length, "authorized document")} retrieved.`;
  for (const item of items) {
    const link = sourceLink(item);
    if (!link) continue;
    const article = document.createElement("article");
    const heading = document.createElement("h3");
    heading.append(link);
    const text = document.createElement("pre");
    text.textContent = item.content;
    article.append(heading, text);
    results.append(article);
  }
}

function isCurrent(account, requestGeneration) {
  return generation === requestGeneration
    && msal.getActiveAccount()?.homeAccountId === account.homeAccountId;
}

async function callApi(token, query, retried, account, requestGeneration) {
  const started = performance.now();
  const response = await fetch(`/api/search?q=${encodeURIComponent(query)}`, {
    headers: { Authorization: `Bearer ${token}` },
    cache: "no-store",
  });
  if (!isCurrent(account, requestGeneration)) return;
  if (!response.ok) recordRequest("Document search", response, started);
  if (response.status === 401 && !retried) {
    const claims = claimsFromChallenge(response.headers.get("www-authenticate"));
    if (claims) {
      challenge = claims;
      pendingQuery = query;
      challengeButton.disabled = false;
      status.textContent = "Additional sign-in is required before this search can continue.";
      challengeButton.hidden = false;
      return;
    }
  }
  if (!response.ok) {
    const body = await response.json().catch(() => null);
    throw new Error(body?.error || `Search failed (${response.status}).`);
  }
  const items = await response.json();
  if (isCurrent(account, requestGeneration)) {
    recordRequest("Document search", response, started, countLabel(items.length, "authorized document"));
    renderResults(items);
  }
}

signInButton.addEventListener("click", async () => {
  try {
    signInButton.disabled = true;
    setAccount(null);
    await msal.loginRedirect({ scopes: [scope], prompt: "select_account" });
  } catch {
    status.textContent = "Sign-in could not be started. Check browser and tenant settings.";
    signInButton.disabled = false;
  }
});

document.querySelector("#search-form").addEventListener("submit", async (event) => {
  event.preventDefault();
  const account = msal.getActiveAccount();
  const query = queryInput.value.trim();
  results.replaceChildren();
  challenge = null;
  pendingChat = null;
  challengeButton.hidden = true;
  if (!account || !/^[A-Za-z0-9 ]{2,80}$/.test(query) || !/[A-Za-z0-9]/.test(query)) {
    status.textContent = "Sign in and enter 2 to 80 letters, numbers, or spaces.";
    return;
  }
  refreshControls(account, true);
  status.textContent = "Searching authorized documents...";
  const requestGeneration = ++generation;
  try {
    const token = await msal.acquireTokenSilent({ account, scopes: [scope] });
    if (isCurrent(account, requestGeneration))
      await callApi(token.accessToken, query, false, account, requestGeneration);
  } catch (error) {
    if (isCurrent(account, requestGeneration))
      status.textContent = error instanceof InteractionRequiredAuthError
        ? "Sign in again to continue."
        : error.message || "Search failed.";
  } finally {
    if (isCurrent(account, requestGeneration)) refreshControls(account);
  }
});

challengeButton.addEventListener("click", async () => {
  const account = msal.getActiveAccount();
  if (!account || !challenge || (!pendingQuery && !pendingChat)) return;
  challengeButton.disabled = true;
  refreshControls(account, true);
  if (pendingChat) showChatWait(pendingChat, true);
  else status.textContent = "Complete additional sign-in to continue.";
  const requestGeneration = ++generation;
  try {
    const token = await msal.acquireTokenPopup({ account, scopes: [scope], claims: challenge, forceRefresh: true });
    if (!isCurrent(account, requestGeneration)) return;
    if (token.account?.homeAccountId !== account.homeAccountId) {
      setAccount(token.account);
      status.textContent = "Account changed. Resume its saved session or start a new request.";
      return;
    }
    const query = pendingQuery;
    const chat = pendingChat;
    challenge = null;
    pendingQuery = null;
    pendingChat = null;
    challengeButton.hidden = true;
    if (chat) {
      showChatWait(chat);
      await callChatApi(token.accessToken, chat, true, account, requestGeneration);
    } else
      await callApi(token.accessToken, query, true, account, requestGeneration);
  } catch {
    if (isCurrent(account, requestGeneration))
      status.textContent = "Additional sign-in failed or was cancelled. Contact the tenant administrator if it persists.";
  } finally {
    if (isCurrent(account, requestGeneration)) {
      challengeButton.disabled = false;
      hideChatWait();
      refreshControls(account);
    }
  }
});

function sessionKey(account, agent) {
  return `obo-chat-session:${account.homeAccountId}:${agent}`;
}

function updateSessionDisplay(account, view) {
  const id = account && sessionStorage.getItem(sessionKey(account, agentInput.value));
  const display = sessionDisplay(Boolean(account), id, view);
  sessionTitle.textContent = display.title;
  sessionDetail.textContent = display.detail;
  sessionReference.textContent = display.reference;
}

function addSessionPage(agent, group, page) {
  if (!Array.isArray(page.sessions) || (page.continuation != null && typeof page.continuation !== "string") ||
      page.sessions.some(session => session.agent !== agent || !/^[0-9a-f]{32}$/i.test(session.id) ||
        !Number.isFinite(session.updatedAt) || !Number.isFinite(session.expiresAt))) {
    throw new Error("The session list response was invalid.");
  }
  const list = group.querySelector("ul");
  for (const session of page.sessions) {
    const item = document.createElement("li");
    const button = document.createElement("button");
    button.type = "button";
    button.disabled = true;
    button.textContent = `App session: …${session.id.slice(-8)}`;
    const dates = document.createElement("span");
    dates.textContent = `Updated ${dateTime.format(new Date(session.updatedAt * 1000))} · Expires ${dateTime.format(new Date(session.expiresAt * 1000))}`;
    button.append(dates);
    button.addEventListener("click", () => {
      agentInput.value = agent;
      void runChat("resume", session.id);
    });
    item.append(button);
    list.append(item);
  }
  const previous = group.querySelector(".load-more");
  if (previous) previous.remove();
  const empty = group.querySelector(".session-list-empty");
  empty.hidden = list.childElementCount > 0 || Boolean(page.continuation);
  if (page.continuation) {
    const more = document.createElement("button");
    more.type = "button";
    more.disabled = true;
    more.className = "load-more";
    more.textContent = "Load more";
    more.addEventListener("click", () => void loadSessionLists([{ agent, group, continuation: page.continuation }]));
    group.append(more);
  }
}

async function loadSessionLists(requests) {
  const account = msal.getActiveAccount();
  if (!account) return;
  const requestGeneration = ++generation;
  refreshControls(account, true);
  status.textContent = "Loading saved conversations...";
  try {
    const token = await msal.acquireTokenSilent({ account, scopes: [scope] });
    for (const { agent, group, continuation } of requests) {
      if (!isCurrent(account, requestGeneration)) return;
      const error = group.querySelector(".session-list-error");
      error.textContent = "";
      try {
        const query = continuation ? `?continuation=${encodeURIComponent(continuation)}` : "";
        const started = performance.now();
        const response = await fetch(`/api/agents/${agent}/sessions${query}`, {
          headers: { Authorization: `Bearer ${token.accessToken}` }, cache: "no-store",
        });
        if (!isCurrent(account, requestGeneration)) return;
        recordRequest(`${agentLabel(agent)} · List sessions`, response, started);
        if (!response.ok) {
          const body = await response.json().catch(() => null);
          throw new Error(body?.error || `Could not list sessions (${response.status}).`);
        }
        const page = await response.json();
        if (!isCurrent(account, requestGeneration)) return;
        addSessionPage(agent, group, page);
      } catch (exception) {
        if (!isCurrent(account, requestGeneration)) return;
        error.textContent = exception.message || "Could not load sessions. Try again.";
      }
    }
    if (isCurrent(account, requestGeneration))
      status.textContent = "Session list loaded. Any errors are shown under the affected agent.";
  } catch (error) {
    if (isCurrent(account, requestGeneration))
      status.textContent = error instanceof InteractionRequiredAuthError
        ? "Sign in again to list saved sessions." : error.message || "Could not list saved sessions.";
  } finally {
    if (isCurrent(account, requestGeneration)) refreshControls(account);
  }
}

browseSessionsButton.addEventListener("click", () => {
  sessionList.replaceChildren();
  const requests = ["prompt", "hosted"].map(agent => {
    const group = document.createElement("div");
    group.className = "session-group";
    const heading = document.createElement("h3");
    heading.textContent = agentLabel(agent);
    const empty = document.createElement("p");
    empty.className = "session-list-empty";
    empty.textContent = "No unexpired sessions found.";
    empty.hidden = true;
    const error = document.createElement("p");
    error.className = "session-list-error";
    group.append(heading, empty, error, document.createElement("ul"));
    sessionList.append(group);
    return { agent, group, continuation: null };
  });
  void loadSessionLists(requests);
});

function renderMessage(label, content, className, date) {
  const message = document.createElement("div");
  message.className = `message ${className}`;
  const header = document.createElement("div");
  header.className = "message-meta";
  const author = document.createElement("strong");
  author.textContent = label;
  header.append(author);
  if (date && Number.isFinite(date.getTime())) {
    const time = timeElement(date);
    time.prepend("Saved ");
    header.append(time);
  }
  const body = document.createElement("p");
  body.className = "message-body";
  body.textContent = content;
  message.append(header, body);
  return message;
}

function renderTurn({ question, answer, sources, createdAt, modelCalls, cost }, agent) {
  const article = document.createElement("article");
  article.className = "turn";
  const date = Number.isFinite(createdAt) ? new Date(createdAt * 1000) : null;
  const reply = renderMessage(agentLabel(agent), answer, "message-agent", date);
  const usage = document.createElement("div");
  usage.className = "model-usage";
  const model = document.createElement("p");
  const modelValue = document.createElement("strong");
  modelValue.textContent = modelLabel(modelCalls);
  model.append("Model: ", modelValue);
  const estimate = document.createElement("p");
  const estimateValue = document.createElement("strong");
  estimateValue.textContent = requestCostLabel(cost);
  estimate.append("Request estimate: ", estimateValue);
  usage.append(model, estimate);
  if (cost?.rateCard && cost?.ratesCheckedAt) {
    const basis = document.createElement("p");
    basis.className = "pricing-basis";
    basis.textContent = `${cost.rateCard} · Rates checked ${cost.ratesCheckedAt}`;
    usage.append(basis);
  }
  reply.append(usage);
  reply.append(renderTokenBreakdown("Request token breakdown",
    cost?.currency === "USD" ? cost.breakdown : null, modelCalls));
  const links = sources.map(sourceLink).filter(Boolean);
  if (links.length) {
    const citations = document.createElement("div");
    citations.className = "sources";
    const title = document.createElement("strong");
    title.textContent = "SharePoint sources";
    const list = document.createElement("ul");
    for (const link of links) {
      const item = document.createElement("li");
      item.append(link);
      list.append(item);
    }
    citations.append(title, list);
    reply.append(citations);
  }
  article.append(renderMessage("You", question, "message-user"), reply);
  transcript.append(article);
  chatEmpty.hidden = true;
}

async function callChatApi(token, operation, retried, account, requestGeneration) {
  const { agent, sessionId, question, action } = operation;
  const path = `/api/agents/${agent}`;
  const label = `${agentLabel(agent)} · ${chatActionLabel[action]}`;
  const started = performance.now();
  const response = await fetch(action === "send" ? `${path}/chat` : `${path}/sessions/${sessionId}`, {
    method: action === "send" ? "POST" : action === "delete" ? "DELETE" : "GET",
    headers: { Authorization: `Bearer ${token}`, "Content-Type": "application/json" },
    body: action === "send" ? JSON.stringify({ question, sessionId }) : undefined,
    cache: "no-store",
  });
  if (!isCurrent(account, requestGeneration)) return;
  if (!response.ok) recordRequest(label, response, started);
  if (response.status === 401 && !retried) {
    const claims = claimsFromChallenge(response.headers.get("www-authenticate"));
    if (claims) {
      challenge = claims;
      pendingQuery = null;
      pendingChat = operation;
      challengeButton.disabled = false;
      challengeButton.hidden = false;
      status.textContent = "Additional sign-in is required before this session can continue.";
      return;
    }
  }
  if (!response.ok) {
    const body = await response.json().catch(() => null);
    if (!isCurrent(account, requestGeneration)) return;
    throw new Error(body?.error || `Session request failed (${response.status}).`);
  }
  if (action === "delete") {
    recordRequest(label, response, started);
    sessionStorage.removeItem(sessionKey(account, agent));
    sessionList.replaceChildren();
    clearTranscript();
    conversationCost.hidden = true;
    updateSessionDisplay(account);
    status.textContent = "The saved session was deleted.";
    return;
  }
  const body = await response.json();
  if (!isCurrent(account, requestGeneration)) return;
  sessionStorage.setItem(sessionKey(account, agent), body.sessionId);
  showConversationCost(body.conversationCost);
  if (action === "resume") {
    recordRequest(label, response, started, countLabel(body.turns.length, "saved turn"));
    clearTranscript();
    for (const turn of body.turns) renderTurn(turn, body.agent);
    updateSessionDisplay(account, "history");
    status.textContent = "Saved conversation loaded.";
  } else {
    const tool = Number.isInteger(body.completedToolCalls)
      ? countLabel(body.completedToolCalls, "completed tool call")
      : "Tool outcome not reported";
    recordRequest(label, response, started, `${tool} · ${countLabel(body.sources.length, "source")}`);
    renderTurn({ ...body, question }, agent);
    sessionList.replaceChildren();
    updateSessionDisplay(account, sessionId ? "latest" : "created");
    questionInput.value = "";
    status.textContent = "Turn saved. Resume the session to view its full history.";
  }
}

async function runChat(action, selectedSessionId = null) {
  const account = msal.getActiveAccount();
  if (!account) return;
  const agent = agentInput.value;
  const sessionId = selectedSessionId ?? sessionStorage.getItem(sessionKey(account, agent));
  const question = questionInput.value.trim();
  if (action !== "send" && !sessionId) {
    status.textContent = "No saved session is selected for this account and agent.";
    return;
  }
  if (action === "send" && (!question || question.length > 2000)) {
    status.textContent = "Enter a question of 1 to 2000 characters.";
    return;
  }
  const requestGeneration = ++generation;
  challenge = null;
  pendingChat = null;
  pendingQuery = null;
  challengeButton.hidden = true;
  refreshControls(account, true);
  clearTranscript();
  conversationCost.hidden = true;
  updateSessionDisplay(account);
  showChatWait({ action, agent });
  try {
    const token = await msal.acquireTokenSilent({ account, scopes: [scope] });
    if (isCurrent(account, requestGeneration))
      await callChatApi(token.accessToken, { action, agent, sessionId, question }, false, account, requestGeneration);
  } catch (error) {
    if (isCurrent(account, requestGeneration))
      status.textContent = error instanceof InteractionRequiredAuthError
        ? "Sign in again to continue." : error.message || "Session request failed.";
  } finally {
    if (isCurrent(account, requestGeneration)) {
      hideChatWait();
      refreshControls(account);
    }
  }
}

document.querySelector("#chat-form").addEventListener("submit", event => {
  event.preventDefault();
  void runChat("send");
});
document.querySelector("#resume-session").addEventListener("click", () => void runChat("resume"));
document.querySelector("#delete-session").addEventListener("click", () => void runChat("delete"));
document.querySelector("#new-session").addEventListener("click", () => {
  const account = msal.getActiveAccount();
  if (!account) return;
  generation++;
  sessionStorage.removeItem(sessionKey(account, agentInput.value));
  clearTranscript();
  conversationCost.hidden = true;
  questionInput.value = "";
  refreshControls(account);
  updateSessionDisplay(account);
  challenge = null;
  pendingChat = null;
  pendingQuery = null;
  challengeButton.hidden = true;
  status.textContent = "The next question starts a new session. Previous server-side history expires after 24 hours.";
});
agentInput.addEventListener("change", () => {
  generation++;
  clearTranscript();
  conversationCost.hidden = true;
  questionInput.value = "";
  refreshControls(msal.getActiveAccount());
  updateSessionDisplay(msal.getActiveAccount());
  challenge = null;
  pendingChat = null;
  pendingQuery = null;
  challengeButton.hidden = true;
  status.textContent = "Agent changed. Resume its saved session or send a question.";
});

try {
  await msal.initialize();
  const response = await msal.handleRedirectPromise();
  const accounts = msal.getAllAccounts();
  setAccount(response?.account || msal.getActiveAccount() || (accounts.length === 1 ? accounts[0] : null));
} catch {
  status.textContent = "Sign-in could not be completed. Check tenant settings and try again.";
} finally {
  signInButton.disabled = false;
}
