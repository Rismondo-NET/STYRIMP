"use client"

import { useEffect, useId, useRef } from "react"
import { X } from "lucide-react"
import { OverlayGuardContext } from "./overlay-guard"
import { useBackdropDismiss } from "./useBackdropDismiss"
import { rememberOpener, returnFocus } from "@/lib/opener"

type ModalProps = {
  title: string
  description: string
  children: React.ReactNode
  headerAction?: React.ReactNode
  footer: React.ReactNode
  onClose: () => void
  isBusy?: boolean
  className?: string
  /**
   * Lets a click on the backdrop close the dialog. For a dialog that only shows details or a form
   * that is still empty. Never for one that confirms something or shows a secret once. Changed
   * input keeps it open.
   */
  dismissible?: boolean
  /** For a dialog whose owner knows what would be lost: true keeps it open, false lets it close. */
  dirty?: boolean
}

export default function Modal({ title, description, children, headerAction, footer, onClose, isBusy = false, className, dismissible = false, dirty }: ModalProps) {
  const dialogRef = useRef<HTMLDivElement>(null)
  const closeRef = useRef(onClose)
  const busyRef = useRef(isBusy)
  const openerRef = useRef<HTMLElement | null>(null)
  const titleId = useId()
  const { props: dismiss, registry } = useBackdropDismiss({ close: onClose, busy: isBusy, dirty, panel: () => dialogRef.current })
  useEffect(() => { closeRef.current = onClose; busyRef.current = isBusy }, [onClose, isBusy])
  useEffect(() => {
    const dialog = dialogRef.current
    if (!dialog) return
    // React runs this twice in development. The second time the focus is already in this dialog.
    openerRef.current ??= rememberOpener()
    const opener = openerRef.current
    const previousOverflow = document.body.style.overflow
    document.body.style.overflow = "hidden"
    const focusable = () => Array.from(dialog.querySelectorAll<HTMLElement>('button:not([disabled]), [href], input:not([disabled]), select:not([disabled]), textarea:not([disabled]), [tabindex="0"]')).filter((element) => element.getClientRects().length > 0)
    const initialField = dialog.querySelector<HTMLElement>('.modal-content select:not([disabled]), .modal-content input:not([type="file"]):not([disabled]), .modal-content textarea:not([disabled])')
    ;(initialField || focusable()[0] || dialog).focus()
    function handleKeyDown(event: KeyboardEvent) {
      // A native dialog above this one handles its own Escape and Tab.
      if (event.target instanceof Element && event.target.closest("dialog:modal") && !dialog!.contains(event.target)) return
      if (event.key === "Escape") {
        event.preventDefault()
        event.stopPropagation()
        if (!busyRef.current) closeRef.current()
      }
      if (event.key !== "Tab") return
      const elements = focusable()
      const first = elements[0]
      const last = elements[elements.length - 1]
      if (!first) { event.preventDefault(); dialog!.focus(); return }
      if (!dialog!.contains(document.activeElement) || (event.shiftKey && document.activeElement === first)) { event.preventDefault(); (event.shiftKey ? last : first).focus() }
      else if (!event.shiftKey && document.activeElement === last) { event.preventDefault(); first.focus() }
    }
    document.addEventListener("keydown", handleKeyDown)
    return () => {
      document.removeEventListener("keydown", handleKeyDown)
      document.body.style.overflow = previousOverflow
      returnFocus(opener)
    }
  }, [])
  return (
    <div className="modal-backdrop" role="presentation" {...(dismissible ? dismiss : {})}>
      <div className={className ? `modal-card ${className}` : "modal-card"} ref={dialogRef} tabIndex={-1} role="dialog" aria-modal="true" aria-labelledby={titleId} aria-describedby={titleId + "-description"}>
        <div className="modal-header">
          <div>
            <h3 id={titleId} className="modal-title">{title}</h3>
            <p id={titleId + "-description"} className="modal-description">{description}</p>
          </div>
          {headerAction}
          <button type="button" className="modal-close" disabled={isBusy} onClick={() => { if (!isBusy) onClose() }} aria-label="Close">
            <X aria-hidden="true" />
          </button>
        </div>
        <OverlayGuardContext value={registry}>
          <div className="modal-content">{children}</div>
          <div className="modal-footer">{footer}</div>
        </OverlayGuardContext>
      </div>
    </div>
  )
}


