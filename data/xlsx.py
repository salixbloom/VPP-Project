"""Read the first worksheet of an XLSX file with only the standard library."""

import zipfile
from xml.etree import ElementTree

XLSX_NS = "{http://schemas.openxmlformats.org/spreadsheetml/2006/main}"


def sheet_rows(source):
    """Yields {column_letters: value} for each row of a path or binary file; a blank cell is None."""
    strings, sheet = _strings_and_sheet(source)
    for row in sheet.find(f"{XLSX_NS}sheetData").findall(f"{XLSX_NS}row"):
        yield {
            _column_letters(cell.get("r")): _cell_value(cell, strings)
            for cell in row.findall(f"{XLSX_NS}c")
        }


def _strings_and_sheet(source):
    with zipfile.ZipFile(source) as package:
        root = ElementTree.fromstring(package.read("xl/sharedStrings.xml"))
        strings = []
        for item in root.findall(f"{XLSX_NS}si"):
            texts = item.findall(f".//{XLSX_NS}t")
            strings.append("".join(t.text or "" for t in texts))

        sheet = ElementTree.fromstring(package.read("xl/worksheets/sheet1.xml"))
        return strings, sheet


def _cell_value(cell, strings):
    value = cell.find(f"{XLSX_NS}v")
    if value is None or value.text is None:
        return None
    if cell.get("t") == "s":
        return strings[int(value.text)]
    return value.text


def _column_letters(ref):
    return "".join(ch for ch in ref if ch.isalpha())
