import gzip,xml.etree.ElementTree as et
from pathlib import Path
# Generate a separate two-port test vessel in an isolated mod staging directory.
# The installed NavLab and user content are never overwritten.
import argparse
parser=argparse.ArgumentParser()
parser.add_argument("source",type=Path)
parser.add_argument("destination",type=Path)
args=parser.parse_args()
if args.source.resolve()==args.destination.resolve():
    parser.error("Specify a separate output file")
r=et.fromstring(gzip.open(args.source,'rb').read())
for x in list(r):
    if x.get('ID') not in ('7','8','383','384','386','385','388'):
        r.remove(x)
for x in r:
    if x.tag=='WayPoint':
        x.attrib.pop('linkedto1')
        x.set('linkedto0','404' if x.get('ID')=='385' else '408')
r.extend(et.fromstring('''<root>
<Item name="" identifier="doorwbuttons" linked="386" rect="500,208,24,208" ID="387"/>
<Item name="" identifier="dockingport" linked="384" rect="-568,209,113,209" ID="390"/>
<Item name="" identifier="dockingport" linked="387" rect="456,209,113,209" ID="391"/>
<Structure name="" identifier="ff_x_wall" rect="-512,0,1024,48" ID="392"/>
<Structure name="" identifier="ff_x_wall" rect="-512,304,1024,48" ID="393"/>
<Structure name="" identifier="ff_x_wall" rect="-512,256,48,48" ID="394"/>
<Structure name="" identifier="ff_x_wall" rect="464,256,48,48" ID="395"/>
</root>'''))
for i in range(5):
    et.SubElement(r,'WayPoint',x=str(-384+i*192),y='110',spawn='Human',idcardtags='id_crew',ID=str(396+i))
    et.SubElement(r,'WayPoint',x=str(-384+i*192),y='110',spawn='Path',ID=str(404+i),
         linkedto0=str(403+i if i else 385),linkedto1=str(405+i if i<4 else 388))
with args.destination.open('xb') as f:
    f.write(gzip.compress(et.tostring(r),mtime=0))
