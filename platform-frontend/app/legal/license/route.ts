import { existsSync, readFileSync } from "node:fs"

export const dynamic = "force-static"

export function GET() {
  const path = existsSync("./LICENSE") ? "./LICENSE" : "../LICENSE"
  return new Response(readFileSync(path, "utf8"), { headers: { "Content-Type": "text/plain; charset=utf-8" } })
}
