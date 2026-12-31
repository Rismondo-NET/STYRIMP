import type {} from "next-auth"

type DebugClaims = {
  iss?: string
  aud?: string
  tid?: string
  oid?: string
  sub?: string
  idp?: string
  preferred_username?: string
  email?: string
  scp?: string
  roles?: string[]
}

declare module "next-auth" {
  interface Session {
    staffSynced?: boolean
    kind?: "partner" | "customer"
    accessToken?: string
    error?: unknown
    user: {
      name?: string | null
      email?: string | null
      image?: string | null
      signedInAt?: string
      oid?: string
      tid?: string
      roles?: string[]
      rawClaims?: DebugClaims
      accessTokenClaims?: DebugClaims
    }
  }
}

declare module "next-auth/jwt" {
  interface JWT {
    oid?: string
    tid?: string
    idToken?: string
    accessToken?: string
    accessTokenExpiresAt?: number
    refreshToken?: string
    signedInAt?: string
    staffSynced?: boolean
    error?: unknown
    roles?: string[]
    rawClaims?: DebugClaims
    accessTokenClaims?: DebugClaims
  }
}
