import fs from "node:fs"

// VERSION is in the repository root. The image build copies it beside this file.
const versionFile = ["./VERSION", "../VERSION"].map((file) => new URL(file, import.meta.url)).find((file) => fs.existsSync(file))

/** @type {import("next").NextConfig} */
const nextConfig = {
  env: {
    STYRIMP_VERSION: versionFile ? fs.readFileSync(versionFile, "utf8").trim() : "",
    STYRIMP_REVISION: process.env.STYRIMP_REVISION ?? "",
  },
  output: "standalone",
  // The console resizes no images. Leave the native image libraries out of the server.
  images: { unoptimized: true },
  outputFileTracingExcludes: {
    "next-server": ["./node_modules/sharp/**/*", "./node_modules/@img/**/*", "./node_modules/detect-libc/**/*", "./node_modules/semver/**/*"],
  },
  experimental: {
    mcpServer: true,
  },
  typescript: {
    ignoreBuildErrors: true,
  },
}

export default nextConfig
