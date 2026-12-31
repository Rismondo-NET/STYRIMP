import { useId, type Ref } from "react"
import { Button } from "@/components/ui/button"
import styles from "./discard-dialog.module.css"

type Props = { ref: Ref<HTMLDialogElement>; keep: () => void; discard: () => void; title?: string; description?: string }

/** The question of useLeaveGuard. Escape keeps the input. */
export function DiscardDialog({ ref, keep, discard, title = "Discard the details?", description = "You will lose the details you entered." }: Props) {
  const id = useId()
  return <dialog ref={ref} className={styles.discard} role="alertdialog" aria-labelledby={id + "-title"}
    aria-describedby={id + "-description"} onCancel={event => { event.preventDefault(); keep() }}>
    <h3 id={id + "-title"}>{title}</h3>
    <p id={id + "-description"}>{description}</p>
    <div>
      <Button autoFocus variant="outline" onClick={keep}>Keep editing</Button>
      <Button variant="destructive" onClick={discard}>Discard details</Button>
    </div>
  </dialog>
}
