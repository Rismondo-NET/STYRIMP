import { type NextRequest } from "next/server"
import { safeAuth } from "@/lib/auth"
import { withForwardedOrigin } from "@/lib/auth-origin"
import { beginTrial } from "@/lib/msp-trial"

export const POST = (request: NextRequest) => beginTrial(withForwardedOrigin(request), safeAuth)
