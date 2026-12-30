"use client"

import { useEffect, useId, useRef, type ReactNode } from "react"
import { Button } from "@/components/ui/button"
import { rememberOpener, returnFocus } from "@/lib/opener"
import styles from "./Requests.module.css"

type Props = {
  title: string
  submit: string
  busy: boolean
  disabled?: boolean
  destructive?: boolean
  children: ReactNode
  onSubmit: () => void
  onClose: () => void
}

export default function RequestDialog({ title, submit, busy, disabled, destructive, children, onSubmit, onClose }: Props) {
  const ref = useRef<HTMLDialogElement>(null)
  const id = useId()
  useEffect(() => {
    const dialog = ref.current
    const trigger = rememberOpener()
    dialog?.showModal()
    return () => { dialog?.close(); returnFocus(trigger) }
  }, [])

  return <dialog ref={ref} className={`modal-card ${styles.dialog}`} aria-labelledby={id}
    onCancel={event => { event.preventDefault(); if (!busy) onClose() }}>
    <form onSubmit={event => { event.preventDefault(); if (!busy && !disabled) onSubmit() }}>
      <div className="modal-header"><h2 className="modal-title" id={id}>{title}</h2></div>
      <div className="modal-content">{children}</div>
      <div className="modal-footer">
        <Button type="button" variant="outline" disabled={busy} onClick={onClose}>Cancel</Button>
        <Button type="submit" variant={destructive ? "destructive" : "default"} disabled={disabled || busy}>{busy ? "Saving request..." : submit}</Button>
      </div>
    </form>
  </dialog>
}
