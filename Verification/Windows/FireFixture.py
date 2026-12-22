"""Add two test walls to the private NavLab copy only."""
import gzip
import sys
import xml.etree.ElementTree as ET
from pathlib import Path

source, staged = (Path(s).resolve() for s in sys.argv[1:])
if source == staged or staged.parents[2].name != "Game" or staged.parents[4].name != ".local":
    raise ValueError("Expected an isolated .local/<trial>/Game/LocalMods/AAF-PFO-NavLab copy")
root = ET.fromstring(gzip.decompress(source.read_bytes()))
first = max(int(node.get("ID", 0)) for node in root) + 1
for index, x in enumerate((-24, 296)):
    ET.SubElement(root, "Structure", name="", identifier="ff_y_wall", rect=f"{x},464,48,208", ID=str(first + index))
staged.write_bytes(gzip.compress(ET.tostring(root), mtime=0))

# Both peers must predict the same charge and projectile. Changing only the
# server's MaxChargeTime makes clients locally fire while the server charges.
items = ET.Element("Items")
for gun, charge in (("standard", "0"), ("charged", "0.5"), ("slow", "3")):
    item = ET.SubElement(items, "Item", identifier="aaffire" + gun, variantof="revolver", nameidentifier="revolver")
    ET.SubElement(item, "RangedWeapon", maxchargetime=charge, spread="0", unskilledspread="0")

for ammo, total, structures in (("short", 2, -1), ("normal", 1, -1), ("piercing", 2, -1),
                                ("limited", 3, 1), ("double", 3, 2), ("through", 3, 3), ("tail", 3, -1),
                                ("multi", 2, -1), ("physical", 2, -1)):
    item = ET.SubElement(items, "Item", identifier="aaffire" + ammo, variantof="revolverround",
                         nameidentifier="revolverround")
    ET.SubElement(item, "Projectile", maxtargetstohit=str(total), maxstructurestohit=str(structures),
                  hitscanmaxrange="390" if ammo == "short" else "900",
                  hitscan="false" if ammo == "physical" else "true",
                  hitscancount="3" if ammo == "multi" else "1")

ET.ElementTree(items).write(staged.with_name("FireItems.xml"), encoding="utf-8")
manifest = staged.with_name("filelist.xml")
package = ET.parse(manifest)
ET.SubElement(package.getroot(), "Item", file="%ModDir%/FireItems.xml")
package.write(manifest, encoding="utf-8")
