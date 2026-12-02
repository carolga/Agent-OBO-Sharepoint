export function claimsFromChallenge(header) {
  if (!header || !/\berror="insufficient_claims"/i.test(header)) return null;
  const match = header.match(/\bclaims="([A-Za-z0-9+/=]+)"/i);
  if (!match || match[1].length > 12000) return null;
  try {
    const bytes = Uint8Array.from(atob(match[1]), (character) => character.charCodeAt(0));
    const claims = new TextDecoder("utf-8", { fatal: true }).decode(bytes);
    const parsed = JSON.parse(claims);
    return parsed && typeof parsed.access_token === "object" && parsed.access_token !== null
      && !Array.isArray(parsed.access_token) ? claims : null;
  } catch {
    return null;
  }
}
