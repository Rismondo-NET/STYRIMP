const messages: Record<string, string> = {
  TrialSession: "Your session ended during the trial. Sign in and start the trial again. The active app has not changed.",
  Configuration: "Authentication is not configured correctly yet. Check the environment variables and try again.",
  AccessDenied: "Microsoft sign-in was denied. Please try again or contact support.",
  Verification: "The session could not be verified. Please sign in again.",
}

const staffFallback =
  "Sign-in did not finish. Please try again. If Microsoft showed a consent or redirect address error, ask your administrator to check the STYRIMP - MSP registration. An administrator can also run status.sh on the server."

/** Returns the text for an Auth.js error code, or null when the page was opened without one. */
export function loginErrorMessage(code: string | undefined, staff = false): string | null {
  if (!code) return null
  return Object.hasOwn(messages, code) ? messages[code] : staff ? staffFallback
    : "Customer sign-in did not finish. Please try again or ask your partner administrator to check STYRIMP - Customer Portal."
}
