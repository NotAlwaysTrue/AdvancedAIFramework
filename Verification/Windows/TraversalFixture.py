"""Add a sensor-controlled door, isolated platform and openable shaft to the staged sub."""

import gzip
import sys
import xml.etree.ElementTree as ET
from pathlib import Path

source, staged = (Path(s).resolve() for s in sys.argv[1:])
if source == staged or staged.parents[2].name != "Game" or staged.parents[4].name != ".local":
    raise ValueError("Expected an isolated .local/<trial>/Game/LocalMods/AAF-PFO-NavLab copy")
root = ET.fromstring(gzip.decompress(source.read_bytes()))

items = {n.get("ID"): n for n in root}
# Close off alternate paths to the room on the right.
for key in ("1006","1007","389","390","461","495","496","497","459","481","482","379"):
    root.remove(items[key])
items["46"].set("water","0")
items["46"].set("IsWetRoom","false")
first = max(int(key or 0) for key in items) + 1
for index, (name, rect) in enumerate([
    ("ff_y_wall","1128,208,48,208"), ("ff_x_wall","608,0,128,48"),
    ("ff_x_wall","768,256,128,48"), ("platform","-1888,-336,704,27")]):
    ET.SubElement(root,"Structure",name="",identifier=name,rect=rect,ID=str(first+index),Scale="1" if name=="platform" else "0.5")
door = items["387"].find("ConnectionPanel")
door.find("input[@name='toggle']").clear()
door[0].set("name","toggle")
ET.SubElement(door.find("input[@name='set_state']"),"link",w="1005",i="1")
sensor = items["1004"]
sensor.set("identifier","motiondetector")
sensor.set("rect","501,114,22,21")
sensor.find("ConnectionPanel/output").set("name","state_out")
ET.SubElement(sensor,"MotionSensor",Target="Any",RangeX="85",RangeY="95",MinimumVelocity="0",
              UpdateInterval="0.05",Output="1",FalseOutput="0")
items["1005"].find("Wire").set("nodes","512;104;512;104")
staged.write_bytes(gzip.compress(ET.tostring(root), mtime=0))
