# kenshi-excavation (`excavation` 2.1.3)

Dig bases into the terrain on several levels, and explore living caves: dens, hideouts, camps, ruins and whole underground towns with shops, guards, guides and ore veins.

- Touches: terrain, caves, buildings, jobs, population, towns, shops, dialogue, lighting, camera, multiplayer
- API: Excavation.ExcavationApi v1, by reflection, plain types only. Caves() lists each cave: id, kind, entrance, innermost room, occupied, taken. Take(caveId, modId) keeps residents out of an empty cave for 3 game days, Release gives it back.
- With fleshandfear: It reads Caves(): caves shelter from cold, heat and storms
- With The Wasteland Remembers: Towns nearby talk about caves cleared, underground towns found and ore fights won
- With Vehicle Framework: Vehicles stand over caves and drive into tunnels they fit in
- Planned: Excavation Towns: founding and running your own underground town, as a separate mod
