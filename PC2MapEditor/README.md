# PC2 Map Editor

Editor for the city maps of Pizza Connection 2 (`Isokarten\*.iso`).

The game is located through Steam, otherwise you are asked for its folder. Choose a city from the **City**
menu, edit and save. The first save keeps the untouched map as `<City>.iso.original`;
**File > Restore original map** brings it back.

| Tool | Use |
| --- | --- |
| 1 Select | Click to select, drag or arrow keys to move, `R` next orientation, `Del` delete, `Q` use as brush |
| 2 Place | Places the object chosen in the list, `R` changes its orientation |
| 3 Erase | Removes the clicked object |
| 4 Zebra crossings | Toggles the crossing flag of a tile |
| 5 Footpaths | Click adds a waypoint connected to the selected one, drag moves it, `Ctrl`+click connects or disconnects |
| 6 Roads | The same for cars, connections are one-way |

Mouse wheel zooms, right or middle button drags the view, `F5`-`F9` toggle layers.

Large buildings consist of several objects (`H_KNASTA0`, `H_KNASTB0`, `H_KNASTC0`, ...) that are placed separately.

**Edit > Population** (`Ctrl+P`) changes the number of people and the share of the eight groups. These settings
(`BEVOELKERUNG`, `VOLK`) are in `daten\<city>.ini` inside `Resources\main.pak`, not in the map, so they are written
as soon as the dialog is confirmed. The untouched file is kept as `Isokarten\<city>.ini.original`.

**Street** builds a straight street along the dragged tiles: two lanes, a footpath on both sides, the waypoints and the
zebra crossings. An end within two tiles of another street is connected to it, other ends become a turning place.
Small objects on the lanes are removed. Buildings in the way are outlined in red and stay, so move or delete them.

**Ground** copies pieces of the ground picture: `Ctrl`+click (or `Q`) picks a tile, clicking or dragging paints with it
and its surroundings, `+` and `-` change the brush size. This only changes the picture, not where cars and people go.

**Water** turns the dragged rectangle into a basin with banks, `Shift`+drag fills it up with paving. Water keeps one tile
away from streets, so a canal drawn across a street gets a bridge, and so does a street drawn across water. Footpaths
in the water are led around it. Water that is already in the picture is recognized by its colour. This misses some narrow
canals (mostly in Berlin and Moscow): paint over those once if new water or a bridge should connect to them.
Which tiles are water is stored in `<map>.water` next to an edited map; only the editor uses that file.

The ground is a painting inside `Resources\iso.pak`. Saving one of the game's own maps replaces it there and keeps the
original as `Isokarten\<city>.ground.original`. Other maps get a `<map>.ground.tga` next to them. *Restore original
map* brings back both the map and the ground. Streets cannot be removed again except with undo or by hand.

How new streets are painted: every tile that changes is replaced with a tile of the same city whose surroundings have
the same layout of lanes and crossings and that fits its neighbours best (`GroundPainter`). Water is computed pixel by
pixel, with the banks and arches of the original Paris and New York pictures (`WaterPainter`).

## File format

Little endian, worked out from the loader at `0x4EB900` in `fastfood2.exe`.

```
i32      16                          version
i32      0                           0 = sprite names are included
i32[2]   64, 32                      tile size (16, 8 for restaurant interiors)
i32[2]   72, 72                      visible columns / rows
i32[2]   columns, rows               164 x 164, Paris 152 x 152
i32[2]   start position of the view
i32[4]   visible area left, top, right, bottom
i32[4]   ignored
i32[2]   1, 1
char[30] name of the ground picture (ignored for cities)
u16      highest waypoint id
i32      0
i32[2]   number of footpath and road waypoints
Waypoint[...]                        footpaths first, then roads
Cell[...]                            until columns * rows cells are covered
i32      0                           1 = i32 n and n+1 more i32 follow
```

**Waypoint** (34 bytes): `u8 0, u16 id, u8 0, u8 0, i32 cell, i32 x, i32 y, i16 links[8], u8 ?`. Links are
indices into the same list, -1 = none. `x = (rows - row + column) * 32 + 32`, `y = (row + column) * 16 + 48`.

**Cell**: either `i32 1, i32 n` for n empty cells, or

```
i32      0
i32      cell index                  row * columns + column
i16      -1
i32      crossing                    0 = zebra crossing, otherwise -1
i32[3]   0
i32      -1
u8[4]    0
i32      floor sprite                -1 in cities; followed by char[50] name if >= 0
i32      object sprite               followed by char[50] name if >= 0
```

Sprite numbers are positions in `isodaten\isodaten.idx`. If the name does not match, the game looks it up by name.

**`.pak`**: at `0x60` the directory size, at `0x6C` the directory (`byte = (raw - position) ^ 0xAA`): count, then
per file `i64 time, i32 size, i32 offset, i32 name offset`, then the names. Offsets count from `0x6C`.

**`.spr`**: `i32 data size, u8 8, u8 flags, u8 8, i16 width, height, x, y, i32, u16 canvas width, height`,
transparent index at byte 29, 33 bytes in total. Then the pixels (transparent index followed by a run length)
and a BGR palette.
