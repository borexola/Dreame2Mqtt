# Property and code tables

`DreameCatalog.g.cs` (which property and action numbers exist) and `DreameCodes.g.cs` (what the numbers a robot
reports stand for) are generated from `types.py` of [Tasshack/dreame-vacuum](https://github.com/Tasshack/dreame-vacuum)
(MIT licence), which holds the most complete public list of Dreame's vendor properties.

To regenerate after that project adds properties:

```bash
git clone --depth 1 https://github.com/Tasshack/dreame-vacuum /tmp/dreame-vacuum
TYPES=/tmp/dreame-vacuum/custom_components/dreame_vacuum/dreame/types.py
python3 tools/catalog/gen_catalog.py "$TYPES" src/Dreame2Mqtt/Dreame/DreameCatalog.g.cs
python3 tools/catalog/gen_codes.py   "$TYPES" src/Dreame2Mqtt/Dreame/DreameCodes.g.cs
dotnet test
```

The scripts only read the file as text; they do not import or run it. The tables in this repository were generated
from commit `fb5d3754`.

How often each property is read (`PollTier`) is decided in `gen_catalog.py`: state every poll, settings and
consumables every two minutes, large or rarely changing values every ten minutes, and the map transport properties never.
