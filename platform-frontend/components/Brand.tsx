import { cn } from "@/lib/utils"

/** The IMP family mark. Eyes and the second half of the wordmark carry the product colour. */
export default function Brand({ className }: { className?: string }) {
  return (
    <span className={cn("brand-lockup", className)} role="img" aria-label="STYRIMP">
      <svg className="brand-symbol" viewBox="0 0 128 128" aria-hidden="true" focusable="false">
        <path fill="currentColor" d="M106.5 5C117 14 121 28 115 39 112 45 104 49 97 54L91 46C100 41 108 34 109 24 110 17 108 11 106.5 5ZM21.5 5C11 14 7 28 13 39 16 45 24 49 31 54L37 46C28 41 20 34 19 24 18 17 20 11 21.5 5ZM114 59C111 68 106 73 101 76L99 66C103 63 108 60 114 59ZM14 59C17 68 22 73 27 76L29 66C25 63 20 60 14 59ZM92 90 90 97 64 124 38 97 36 90 64 116Z" />
        <path className="brand-eyes" d="M95 58C84 66 73 74 67 84 72 90 84 91 92 88ZM33 58C44 66 55 74 61 84 56 90 44 91 36 88Z" />
      </svg>
      <span className="brand-wordmark" aria-hidden="true">STYR<span>IMP</span></span>
    </span>
  )
}
