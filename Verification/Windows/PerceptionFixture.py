"""Replace one door with its windowed counterpart on the isolated NavLab copy."""
import gzip
import sys
import xml.etree.ElementTree as ET
from pathlib import Path

source, staged = (Path(arg).resolve() for arg in sys.argv[1:])
if source == staged or staged.parents[2].name != "Game" or staged.parents[4].name != ".local":
    raise ValueError("Expected an isolated .local/<trial>/Game/LocalMods/AAF-PFO-NavLab copy")
root = ET.fromstring(gzip.decompress(source.read_bytes()))
door = root.find("Item[@ID='387']")
if door is None or door.get("identifier") != "door":
    raise ValueError("Unexpected NavLab door")
door.set("identifier", "windoweddoor")
staged.write_bytes(gzip.compress(ET.tostring(root), mtime=0))
