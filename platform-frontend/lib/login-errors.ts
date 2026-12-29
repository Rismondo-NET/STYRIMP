const messages: Record<string, string> = {
  Configuration: "Authentication is not configured correctly yet. Check the environment variables and try again.",
  AccessDenied: "Microsoft sign-in was denied. Please try again or contact support.",
  Verification: "The session could not be verified. Please sign in again.",
}

const fallback =
  "Sign-in did not finish. Choose Sign in with Microsoft to try again. If Microsoft showed a consent or redirect address error, ask your administrator to check the sign-in app registration. An administrator can also run status.sh on the server."

/** Returns the text for an Auth.js error code, or null when the page was opened without one. */
export function loginErrorMessage(code: string | undefined): string | null {
  if (!code) return null
  return Object.hasOwn(messages, code) ? messages[code] : fallback
}
