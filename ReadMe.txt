Wings in the Wild - Patcher

A Synthesis patcher for Skyrim SE/AE. It forwards the critterspawn scripts added by
Wings in the Wild onto records that other mods overwrite, and onto the seasonal / swapped variants of those plants, so the critters still spawn when other mods change the trees and flora.

Requires Wings in the Wild.esp to be active in your load order.

What it does
Forwards the critterspawn script onto:
1. Base tree and flora records where another mod wins the conflict, merging the script in
alongside any scripts the winning record already has.
2. Seasonal variants whose EditorID ends in SPR, SUM or AUT and contains the base name
(for example TreeThicket01SUM, TreeTundraShrub07CathedralSUM).
3. Base Object Swapper swap targets read from Data/Seasons and SWAP inis.
Winter variants are skipped so critters do not appear on snow covered models.

Adding it to Synthesis
Double click the .synth file with Synthesis open, or add it manually as
a solution patcher pointing at WingsInTheWild-patcher.csproj.
Run Synthesis through your mod manager so it can see all of your mods.