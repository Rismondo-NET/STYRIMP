export type SignInResult = { state: "ready" } | { state: "refused"; message: string } | { state: "failed" }

/** Asks the API to create or update the record of the signed-in user. Only the API decides who gets access. */
export async function finishSignIn(apiUrl: string, accessToken: string | undefined, send: typeof fetch = fetch, staffCallback = false): Promise<SignInResult> {
  if (!accessToken) return { state: "failed" }

  try {
    const response = await send(`${apiUrl}/api/auth/sync-login`, {
      method: "POST",
      headers: { Authorization: `Bearer ${accessToken}`, ...(staffCallback && { "X-STYRIMP-Staff-Callback": "1" }) },
      cache: "no-store",
      redirect: "error",
    })
    const payload = await response.json().catch(() => null) as { userId?: unknown; message?: unknown } | null
    // Without the user record the dashboard would send the user straight back here.
    if (response.ok && typeof payload?.userId === "string" && payload.userId) return { state: "ready" }
    if (response.status !== 403) return { state: "failed" }

    return { state: "refused", message: typeof payload?.message === "string" ? payload.message : "Staff sign-in was refused. Use a partner member account or open customer sign-in." }
  } catch {
    return { state: "failed" }
  }
}
