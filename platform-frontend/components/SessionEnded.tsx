"use client"

import { useEffect, useRef } from "react"
import { endedMessage } from "@/lib/session-ended"
import { Button } from "@/components/ui/button"

export default function SessionEnded() {
  const dialog = useRef<HTMLDialogElement>(null)
  useEffect(() => {
    function show() {
      if (!dialog.current?.open) dialog.current?.showModal()
    }
    window.addEventListener("styrimp:sign-in-ended", show)
    if (document.documentElement.dataset.signInEnded) show()
    return () => window.removeEventListener("styrimp:sign-in-ended", show)
  }, [])
  return <dialog className="session-ended" ref={dialog} aria-labelledby="session-ended-message">
    <p id="session-ended-message">{endedMessage}</p>
    <div>
      <Button onClick={() => window.location.reload()}>Reload page</Button>
      <Button variant="outline" onClick={() => dialog.current?.close()}>Stay on this page</Button>
    </div>
  </dialog>
}
