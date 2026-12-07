# Hive Stats Overlay

Displays Hive player statistics in game for bedwars, skywars, murder mystery, hide & seek, sg, bridge and ctf

## Features

- All time and monthly statistics
- Separate columns and sorting settings for every supported game
- Configurable scale, dimensions, layout, sorting & more
- Automatic game detection

Player statistics are fetched from Hive Backpack. Its API now requires authorization, so
anonymous requests return HTTP 401 and live stats cannot be fetched until supported access
is available. The overlay shows `401` for this response and continues to use previously
cached stats when available.

made by beavermon 
thanks jqms for helping
