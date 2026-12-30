"use client"

import { useState } from "react"
import { Button } from "@/components/ui/button"
import Modal from "@/components/ui/modal"
import { Drawer } from "@/components/inventory/InventoryTable"
import RequestDialog from "@/components/licenses/RequestDialog"

type Open = "details" | "form" | "busy" | "plain" | null

/** Fictional rows behind every overlay, so a click that falls through to the page shows up in the log. */
export default function OverlaysPreview() {
  const [open, setOpen] = useState<Open>(null)
  const [nested, setNested] = useState<"modal" | "dialog" | null>(null)
  const [log, setLog] = useState<string[]>([])
  const [name, setName] = useState("")
  const note = (entry: string) => setLog(entries => [...entries, entry])
  const closeOuter = () => { setNested(null); setOpen(null); note("closed " + open) }
  return <main>
    <h1>Overlay checks</h1>
    <p>
      <Button id="open-details" onClick={() => setOpen("details")}>Open details</Button>
      <Button id="open-form" onClick={() => setOpen("form")}>Open form</Button>
      <Button id="open-busy" onClick={() => setOpen("busy")}>Open busy</Button>
      <Button id="open-plain" onClick={() => setOpen("plain")}>Open plain modal</Button>
    </p>
    <output id="log">{log.join(" | ")}</output>
    <div id="list" style={{ height: 900, overflow: "auto" }}>
      {Array.from({ length: 40 }, (_, i) => <p key={i} onClick={() => note("row " + i)}>
        <label><input type="checkbox" aria-label={"Select row " + i} /> Example row {i + 1}</label>{" "}
        <button type="button" onClick={() => note("button " + i)}>Act {i + 1}</button>{" "}
        <a href={"#link-" + i} onClick={() => note("link " + i)}>Link {i + 1}</a>
      </p>)}
    </div>
    {open === "details" && <Drawer title="Example details" close={closeOuter} footer={<Button variant="outline" onClick={closeOuter}>Close</Button>}>
      <p>Only details are shown here.</p>
      <Button id="nested-modal" onClick={() => setNested("modal")}>Show more</Button>
      <Button id="nested-dialog" onClick={() => setNested("dialog")}>Confirm something</Button>
      <p id="selectable">Text that can be selected in the panel.</p>
      {nested === "modal" && <Modal title="More details" description="Details only." dismissible onClose={() => { setNested(null); note("closed modal") }}
        footer={<Button onClick={() => { setNested(null); note("closed modal") }}>Close</Button>}>Example text.</Modal>}
      {nested === "dialog" && <RequestDialog title="Confirm example" submit="Confirm" busy={false} onSubmit={() => setNested(null)} onClose={() => { setNested(null); note("closed dialog") }}>
        <p>This asks for a decision.</p>
      </RequestDialog>}
    </Drawer>}
    {open === "form" && <Drawer title="Example form" close={closeOuter} footer={<Button variant="outline" onClick={closeOuter}>Cancel</Button>}>
      <label>Name <input className="ui-input" id="field" value={name} onChange={event => setName(event.target.value)} /></label>
    </Drawer>}
    {open === "busy" && <Drawer title="Example save" busy close={closeOuter} footer={<Button variant="outline" disabled>Close</Button>}>
      <p>Saving...</p>
    </Drawer>}
    {open === "plain" && <Modal title="Example form" description="A form that is still empty." dismissible onClose={closeOuter}
      footer={<Button variant="outline" onClick={closeOuter}>Cancel</Button>}>
      <label>Name <input className="ui-input" id="plain-field" /></label>
    </Modal>}
  </main>
}
