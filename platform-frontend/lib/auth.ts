import { authDestination, staffLogin } from "./sign-in-return"
import { getPlatformApiUrl } from "./api"
import { finishSignIn } from "./finish-sign-in"
import { hasOnlyKnownRoles } from "./roles"
import { headers } from "next/headers"
import { customerApp, customerConfig, customerCookies } from "./customer-auth"
import NextAuth, { type NextAuthConfig } from "next-auth"
import type { JWT } from "next-auth/jwt"
import { MspRollbackPendingError, mspRollbackPending, readMspApp, staffSessionKey, type StaffApp } from "@/lib/client-secrets/store.mjs"

const tenantId = process.env.AZURE_AD_TENANT_ID
const issuer = `https://login.microsoftonline.com/${tenantId}/v2.0`
const tokenEndpoint = `https://login.microsoftonline.com/${tenantId}/oauth2/v2.0/token`
const accessTokenRefreshBufferMs = 60_000

if (!tenantId || !process.env.AZURE_AD_CLIENT_ID) {
  throw new Error("Missing Azure AD authentication environment variables.")
}

function decodeJwtPayload(token: string): Record<string, unknown> | null {
  const parts = token.split(".")
  if (parts.length < 2) {
    return null
  }

  try {
    const base64 = parts[1].replace(/-/g, "+").replace(/_/g, "/")
    const padded = base64.padEnd(Math.ceil(base64.length / 4) * 4, "=")
    return JSON.parse(Buffer.from(padded, "base64").toString("utf8"))
  } catch {
    return null
  }
}

function normalizeRoles(roles: unknown): string[] {
  if (Array.isArray(roles)) {
    return roles.filter((value): value is string => typeof value === "string")
  }

  if (typeof roles === "string" && roles.length > 0) {
    return [roles]
  }

  return []
}

function staffIdentity(accessToken: string) {
  const claims = decodeJwtPayload(accessToken)
  const partner = tenantId?.toLowerCase()
  if (!claims || !partner || !/^[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}$/.test(partner) ||
      /^0[-0]+$/.test(partner) || typeof claims.tid !== "string" || claims.tid.toLowerCase() !== partner ||
      (claims.acct !== "0" && claims.acct !== 0)) return null

  const ids = [claims.oid, claims["http://schemas.microsoft.com/identity/claims/objectidentifier"]]
    .filter(value => value !== undefined)
  if (ids.length !== 1 || typeof ids[0] !== "string" ||
      !/^[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}$/i.test(ids[0]) || /^0[-0]+$/.test(ids[0])) return null

  // As in StaffMembership.Classify, an outside provider overrides the member claim.
  const providers = [claims.idp, claims["http://schemas.microsoft.com/identity/claims/identityprovider"]]
    .filter(value => value !== undefined)
  if (providers.length > 1) return null
  for (const provider of providers) {
    if (typeof provider !== "string" || !/^https?:\/\//i.test(provider)) return null
    try {
      const path = new URL(provider).pathname
      if (path.split("/").some(part => /^[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}$/i.test(part) &&
          part.toLowerCase() !== partner)) return null
    } catch { return null }
  }
  const roles = normalizeRoles(claims.roles)
  return hasOnlyKnownRoles(roles) && roles.some(role => role === "Partner.Admin" || role === "Partner.DeviceOperator")
    ? { oid: ids[0].toLowerCase(), roles } : null
}

/** Only wording. Access is decided by staffIdentity and again by the API. */
function staffRefusal(acct: unknown) {
  if (acct === "1" || acct === 1) return "StaffGuest"
  return acct === "0" || acct === 0 ? "StaffAccess" : "StaffMembership"
}

function extractClaimSet(claims: Record<string, unknown> | null) {
  return {
    iss: typeof claims?.iss === "string" ? claims.iss : undefined,
    aud: typeof claims?.aud === "string" ? claims.aud : undefined,
    tid: typeof claims?.tid === "string" ? claims.tid : undefined,
    oid: typeof claims?.oid === "string" ? claims.oid : undefined,
    sub: typeof claims?.sub === "string" ? claims.sub : undefined,
    idp: typeof claims?.idp === "string" ? claims.idp : undefined,
    preferred_username:
      typeof claims?.preferred_username === "string"
        ? claims.preferred_username
        : undefined,
    email: typeof claims?.email === "string" ? claims.email : undefined,
    scp: typeof claims?.scp === "string" ? claims.scp : undefined,
    roles: normalizeRoles(claims?.roles),
  }
}

function getAccessTokenExpiry(accessToken: string): number | undefined {
  const claims = decodeJwtPayload(accessToken)
  return typeof claims?.exp === "number" ? claims.exp * 1000 : undefined
}

// Entra decided that this user has to sign in again. Everything else, such as an outage or an
// expired client secret, is temporary for the user and keeps the session.
const rejectedRefresh = new Set<unknown>(["invalid_grant", "interaction_required", "login_required", "consent_required"])

async function refreshAccessToken(token: JWT, app: StaffApp) {
  // Without a refresh token the user signs in again. Auth.js ends the session for null.
  if (!token.refreshToken) return null

  try {
    const { clientId, clientSecret } = app
    const response = await fetch(tokenEndpoint, {
      method: "POST",
      headers: {
        "Content-Type": "application/x-www-form-urlencoded",
      },
      body: new URLSearchParams({
        client_id: clientId,
        client_secret: clientSecret,
        grant_type: "refresh_token",
        refresh_token: token.refreshToken,
        scope: `openid profile email offline_access api://${clientId}/access_as_user`,
      }),
    })

    const refreshed = await response.json()

    if (rejectedRefresh.has(refreshed?.error)) return null

    if (!response.ok) {
      throw new Error("Token refresh failed.")
    }

    if (typeof refreshed.access_token !== "string") return null
    const accessClaims = decodeJwtPayload(refreshed.access_token)

    return {
      ...token,
      staffSynced: false,
      accessToken: refreshed.access_token,
      accessTokenExpiresAt:
        typeof refreshed.expires_in === "number"
          ? Date.now() + refreshed.expires_in * 1000
          : getAccessTokenExpiry(refreshed.access_token),
      refreshToken: refreshed.refresh_token ?? token.refreshToken,
      accessTokenClaims: extractClaimSet(accessClaims),
      roles: normalizeRoles(accessClaims?.roles),
      error: undefined,
    }
  } catch {
    return {
      ...token,
      error: "RefreshAccessTokenError",
    }
  }
}

function isRecoverableSessionError(error: unknown) {
  if (!(error instanceof Error)) {
    return false
  }

  return error.name === "JWTSessionError" || error.message.includes("no matching decryption secret")
}

export async function safeAuth() {
  try {
    const app = await customerApp()
    if (app) {
      const incoming = await headers()
      const secure = incoming.get("x-forwarded-proto")?.split(",")[0].trim() === "https"
      const cookies = incoming.get("cookie") ?? ""
      // A single, deterministic choice across the page, loopback and API.
      // Never combine claims from one session with the token from another.
      const staffCookie = splitHost(incoming.get("x-styrimp-portal"))
        ? /(?:^|;\s*)__Host-authjs\.session-token(?:\.\d+)?=/
        : /(?:^|;\s*)(?:__Secure-)?authjs\.session-token(?:\.\d+)?=/
      if (!staffCookie.test(cookies) &&
          /(?:^|;\s*)(?:__Host-)?customer\.session(?:\.\d+)?=/.test(cookies))
        return await NextAuth(customerConfig(app, secure)).auth()
    }
    const staff = await auth()
    return staff ? { ...staff, kind: "partner" as const } : null
  } catch (error) {
    if (error instanceof MspRollbackPendingError) return null
    if (isRecoverableSessionError(error)) {
      console.warn("[auth] Recoverable session decode failure; treating request as signed out.")
      return null
    }

    // A damaged staff store must leave the customer portal and sign-in page available.
    try { await readMspApp() } catch { return null }
    throw error
  }
}

// Only Caddy sets this header. Loopback calls carry it through to the same cookie jar.
export async function portalMode() {
  return (await headers()).get("x-styrimp-portal")
}

const splitHost = (mode: string | null) => mode === "customer" || mode === "admin"

export const { handlers, auth, signIn, signOut } = NextAuth(async () => signInConfig(await portalMode()))

const signInConfig = async (mode: string | null): Promise<NextAuthConfig> => {
  const app = await readMspApp()
  return staffConfig(mode, app)
}

const staffConfig = (mode: string | null, app: StaffApp, { clientId, clientSecret } = app): NextAuthConfig => ({
  secret: staffSessionKey(app),
  logger: { error() { console.warn("[auth] Staff authentication failed.") } },
  ...(splitHost(mode) && { cookies: customerCookies(true, "authjs") }),
  trustHost: true,
  providers: [
    {
      id: "azure-ad",
      name: "Azure Active Directory",
      type: "oidc",
      issuer,
      clientId,
      clientSecret,
      checks: ["pkce", "state", "nonce"],
      idToken: true,
      authorization: {
        params: {
          scope: `openid profile email offline_access api://${clientId}/access_as_user`,
          prompt: "select_account",
        },
      },
      profile(profile) {
        return {
          id: profile.oid,
          name: profile.name ?? profile.preferred_username ?? null,
          email: profile.preferred_username ?? profile.email ?? null,
          image: null,
        }
      },
    },
  ],
  callbacks: {
    redirect({ baseUrl, url }) {
      return baseUrl + (mode === "customer" ? "/login" : authDestination(baseUrl, url, "staff"))
    },
    // Say why before Auth.js drops the session. The jwt callback below still refuses the same tokens.
    signIn({ account }) {
      // The confirmation deadline can pass during an OIDC exchange or refresh.
      if (mspRollbackPending(app)) return false
      if (mode === "customer" || !account?.access_token || staffIdentity(account.access_token)) return true
      const code = staffRefusal(decodeJwtPayload(account.access_token)?.acct)
      console.warn(`Staff sign-in refused: ${code}.`)
      return `${staffLogin}?error=${code}`
    },
    async jwt({ token, account, profile }) {
      if (mode === "customer" || mspRollbackPending(app) || (account && !account.access_token)) return null
      if (account?.id_token) {
        const claims = decodeJwtPayload(account.id_token)
        token.idToken = account.id_token
        token.signedInAt = new Date().toISOString()
        token.tid = typeof claims?.tid === "string" ? claims.tid : undefined
        token.rawClaims = extractClaimSet(claims)
        token.name = typeof claims?.name === "string" ? claims.name : typeof profile?.name === "string" ? profile.name : token.name
        token.email =
          typeof claims?.preferred_username === "string"
            ? claims.preferred_username
            : typeof profile?.email === "string"
              ? profile.email
              : token.email
      }

      if (account?.access_token) {
        const accessClaims = decodeJwtPayload(account.access_token)
        token.accessToken = account.access_token
        token.accessTokenExpiresAt =
          typeof account.expires_at === "number"
            ? account.expires_at * 1000
            : getAccessTokenExpiry(account.access_token)
        token.refreshToken = account.refresh_token ?? token.refreshToken
        token.accessTokenClaims = extractClaimSet(accessClaims)
        token.roles = normalizeRoles(accessClaims?.roles)
        token.error = undefined
      }

      // Check the original access token on old cookies too, before attempting a refresh.
      const original = token.accessToken && staffIdentity(token.accessToken)
      if (!original) return null

      const current = typeof token.accessTokenExpiresAt === "number" &&
        Date.now() < token.accessTokenExpiresAt - accessTokenRefreshBufferMs ? token : await refreshAccessToken(token, app)
      if (!current || mspRollbackPending(app)) return null
      const identity = current === token ? original : staffIdentity(current.accessToken)
      if (!identity || identity.oid !== original.oid) return null
      // Only a new OIDC login can clear an old customer link. Replaying /signed-in
      // or refreshing a cookie never sends the callback header.
      if (account?.id_token && current === token) {
        const result = await finishSignIn(getPlatformApiUrl(), current.accessToken, fetch, true)
        current.staffSynced = result.state === "ready"
      }
      return mspRollbackPending(app) ? null : { ...current, ...identity }
    },
    async session({ session, token }) {
      if (session.user) {
        session.user.signedInAt = token.signedInAt
        session.user.oid = token.oid
        session.user.tid = token.tid
        // Older cookies may still carry roles copied from an ID token before a refresh.
        session.user.roles = token.roles
        session.user.rawClaims = token.rawClaims
        session.user.accessTokenClaims = token.accessTokenClaims
        session.user.name = token.name ?? session.user.name
        session.user.email = token.email ?? session.user.email
      }

      session.staffSynced = token.staffSynced === true
      session.accessToken = token.accessToken
      session.error = token.error

      return session
    },
  },
  pages: {
    signIn: mode === "customer" ? "/login" : staffLogin, error: mode === "customer" ? "/login" : staffLogin,
  },
})
