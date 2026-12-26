"""Add remote, sealed equipment rooms to a disposable copy of NavLab."""
import gzip
from pathlib import Path
import sys
import xml.etree.ElementTree as ET

source, staged = (Path(arg).resolve() for arg in sys.argv[1:3])
boxes = int(sys.argv[3]) if len(sys.argv) == 4 else 4
if len(sys.argv) > 4 or not 0 <= boxes <= 4:
    raise ValueError("Expected 0 to 4 junction boxes per remote room")
if source == staged or staged.parents[2].name != "Game" or staged.parents[4].name != ".local":
    raise ValueError("Expected an isolated .local/<trial>/Game/LocalMods/AAF-PFO-NavLab copy")
root = ET.fromstring(gzip.decompress(source.read_bytes()))
if len(root.findall("Hull")) != 45:
    raise ValueError("Expected the original 45-room NavLab")
next_id = max(int(node.get("ID", "0")) for node in root.iter()) + 1
for i in range(512):
    # Leave the occupied central decks, acoustic graph and sight lines unchanged.
    x = (i % 32 - 16) * 512
    y = (i // 32 - 8) * 256 + (2560 if i >= 256 else -2048)
    ET.SubElement(root, "Hull", RoomName=f"Annex {i:03}", rect=f"{x},{y},512,256",
                  ID=str(next_id), water="0", Oxygen="131072")
    next_id += 1
    for j in range(boxes):
        ET.SubElement(root, "Item", name="", identifier="junctionbox",
                      rect=f"{x+48+j*120},{y-80},55,88", ID=str(next_id))
        next_id += 1
staged.write_bytes(gzip.compress(ET.tostring(root), mtime=0))
