import type { Metadata } from "next"
import localFont from "next/font/local"
import "./globals.css"

// Fonts are part of the repository, so a build needs no connection to Google.
// They are not preloaded because Windows shows Segoe UI and never uses them.
const plexSans = localFont({
  src: [
    { path: "./fonts/IBMPlexSans-Regular.woff2", weight: "400" },
    { path: "./fonts/IBMPlexSans-Medium.woff2", weight: "500" },
    { path: "./fonts/IBMPlexSans-SemiBold.woff2", weight: "600" },
  ],
  variable: "--font-ui",
  display: "swap",
  preload: false,
})
const plexMono = localFont({
  src: [
    { path: "./fonts/IBMPlexMono-Regular.woff2", weight: "400" },
    { path: "./fonts/IBMPlexMono-Medium.woff2", weight: "500" },
  ],
  variable: "--font-code",
  display: "swap",
  preload: false,
  adjustFontFallback: false,
})

export const metadata: Metadata = {
  title: "STYRIMP",
  description: "Your inbox isn't a service portal. Self-service for Microsoft licences, Azure and devices.",
}

const themeInitScript = `
  (() => {
    try {
      let storedTheme = window.localStorage.getItem("styrimp-theme")
      if (storedTheme === null) {
        storedTheme = window.localStorage.getItem("skye-theme")
        if (storedTheme === "light" || storedTheme === "dark" || storedTheme === "system") {
          try { window.localStorage.setItem("styrimp-theme", storedTheme) } catch {}
        }
      }
      if (storedTheme === "light" || storedTheme === "dark") {
        document.documentElement.dataset.theme = storedTheme
      } else {
        document.documentElement.removeAttribute("data-theme")
      }
    } catch (error) {
      document.documentElement.removeAttribute("data-theme")
    }
    try {
      if (window.localStorage.getItem("styrimp-nav") === "rail") document.documentElement.dataset.nav = "rail"
    } catch (error) {}
  })();
`

export default function RootLayout({
  children,
}: {
  children: React.ReactNode
}) {
  return (
    <html lang="en" className={`${plexSans.variable} ${plexMono.variable}`} suppressHydrationWarning>
      <head>
        <script dangerouslySetInnerHTML={{ __html: themeInitScript }} />
      </head>
      <body>{children}</body>
    </html>
  )
}
