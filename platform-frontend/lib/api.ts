export function getPlatformApiUrl() {
  return process.env.PLATFORM_API_URL || "http://127.0.0.1:5000"
}
