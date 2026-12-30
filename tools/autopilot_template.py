"""Rebuild the blank Autopilot workbook with text columns for device identifiers."""
from pathlib import Path
from zipfile import ZipFile, ZipInfo

sheet = "http://schemas.openxmlformats.org/spreadsheetml/2006/main"
relations = "http://schemas.openxmlformats.org/officeDocument/2006/relationships"
package = "http://schemas.openxmlformats.org/package/2006"
mime = "application/vnd.openxmlformats-officedocument.spreadsheetml"
headers = ["Device Serial Number", "Windows Product ID", "Hardware Hash",
           "Manufacturer name", "Device model", "Group Tag"]
cells = "".join(f'<c r="{letter}1" t="inlineStr" s="1"><is><t>{name}</t></is></c>'
                for letter, name in zip("ABCDEF", headers))
files = {
    "[Content_Types].xml": f"""<Types xmlns="{package}/content-types">
      <Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/>
      <Default Extension="xml" ContentType="application/xml"/>
      <Override PartName="/xl/workbook.xml" ContentType="{mime}.sheet.main+xml"/>
      <Override PartName="/xl/worksheets/sheet1.xml" ContentType="{mime}.worksheet+xml"/>
      <Override PartName="/xl/styles.xml" ContentType="{mime}.styles+xml"/>
    </Types>""",
    "_rels/.rels": f"""<Relationships xmlns="{package}/relationships">
      <Relationship Id="rId1" Type="{relations}/officeDocument" Target="xl/workbook.xml"/>
    </Relationships>""",
    "xl/workbook.xml": f"""<workbook xmlns="{sheet}" xmlns:r="{relations}">
      <sheets><sheet name="Devices" sheetId="1" r:id="rId1"/></sheets>
    </workbook>""",
    "xl/_rels/workbook.xml.rels": f"""<Relationships xmlns="{package}/relationships">
      <Relationship Id="rId1" Type="{relations}/worksheet" Target="worksheets/sheet1.xml"/>
      <Relationship Id="rId2" Type="{relations}/styles" Target="styles.xml"/>
    </Relationships>""",
    "xl/styles.xml": f"""<styleSheet xmlns="{sheet}">
      <fonts count="1"><font><sz val="11"/><name val="Calibri"/></font></fonts>
      <fills count="2"><fill><patternFill patternType="none"/></fill><fill><patternFill patternType="gray125"/></fill></fills>
      <borders count="1"><border/></borders>
      <cellStyleXfs count="1"><xf numFmtId="0" fontId="0" fillId="0" borderId="0"/></cellStyleXfs>
      <cellXfs count="2"><xf numFmtId="0" fontId="0" fillId="0" borderId="0" xfId="0"/>
        <xf numFmtId="49" fontId="0" fillId="0" borderId="0" xfId="0" applyNumberFormat="1"/></cellXfs>
      <cellStyles count="1"><cellStyle name="Normal" xfId="0" builtinId="0"/></cellStyles>
    </styleSheet>""",
    "xl/worksheets/sheet1.xml": f"""<worksheet xmlns="{sheet}">
      <cols><col min="1" max="6" width="26" customWidth="1" style="1"/></cols>
      <sheetData><row r="1">{cells}</row></sheetData>
    </worksheet>""",
}

output = Path(__file__).resolve().parents[1] / "platform-frontend/public/autopilot.xlsx"
with ZipFile(output, "w") as archive:
    for path, xml in files.items():
        archive.writestr(ZipInfo(path), xml)
