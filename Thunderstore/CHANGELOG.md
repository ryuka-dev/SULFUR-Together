# Changelog

## 1.15.0 — Gamepads, leaving and rejoining

You can now revive a teammate, enter a sealed boss arena and turn down a vote with a gamepad. Going to the main menu
now leaves the session properly, so you can join again afterwards.

**1.15.0 is built for SULFUR 1.1.2 and won't run on 1.0.x. If you're still on SULFUR 1.0.7, stay on 1.13.0. The host
turns away players on another version of the mod unless that check is switched off, so update together.**

**Gamepad and Steam Deck:**
- **You can revive a teammate with a gamepad.** Stand next to them and hold the game's Interact button. Until now only
  a keyboard key worked. The prompt shows the button for whatever you're playing on. If you have food or another
  consumable selected, a quick tap still uses it, and holding only revives.
- **You can enter a sealed boss arena with a gamepad.** Hold Interact for a moment when the prompt is up. It used to
  take the Enter key, so without a keyboard you waited outside for the whole fight.
- **You can say no to a vote with a gamepad.** Hold the button you inspect your weapon with (D-pad down by default). In
  menus or while you're downed, press and hold the left stick instead. Before this you could only agree, because not
  answering counts as a yes.
- **The text fields on the SULFUR Together page ask Steam for its on-screen keyboard** on a Steam Deck or in Big
  Picture.
- **A gamepad could give away ammo or money by accident.** If you had given some and then reopened the inventory, A
  dropped another box and Y dropped everything, even with no row highlighted. Both buttons now need a row that is
  showing its tooltip.
- **The run stats cards no longer bring up a mouse cursor when you play with a gamepad.** If there are more cards than
  fit on the screen, a line below them says which ones you're looking at.

**Joining and leaving:**
- **Going to the main menu leaves the session.** You used to stay connected without following the host. The Join button
  was greyed out, and only a hotkey got you back.
- **If the host goes to the main menu, the room closes.** It used to stay open, and the next save the host loaded pulled
  everyone into it.
- **When the host closes the room, everyone else gets a message and plays on alone.** Before, their games tried to
  reconnect over and over.
- **If the host doesn't answer, joining stops after about 10 seconds and tells you what to check.** It used to retry
  forever. If the connection drops in the middle of a session, the game still reconnects by itself.
- **A Steam invite did nothing if you hadn't opened the SULFUR Together page yet.** It now works anywhere. If you accept
  one on the title screen, you're asked to load a save and you join once you're in.
- **The Page Down and Page Up hotkeys are gone**, along with their settings in the config file. You follow the host from
  the moment you join until you leave.

**Fixed:**
- **A downed player could still eat the selected consumable.**
- **Holding the revive button sometimes did nothing until you let go and pressed it again**, if the host couldn't start
  the revive yet.
- **The "Hold [E]" line of the revive prompt was small and faint** until the revive had started.
- **Typing Y or N into a text field counted as a vote.**
- **Messages about a failed join or an ended session stay up for 10 seconds instead of 4.** They often came up while the
  screen was still black.

**Known limits:**
- The gamepad changes were tested with emulated Xbox and PlayStation controllers. Not tested yet: a real controller, a
  Steam Deck, Steam's on-screen keyboard, and starting the game from a Steam invite.
- Still not tested in a live game: the Endless card vote and Endless XP, Poltergeists, ambushes other than the
  proximity and locked-room kinds, and the later phases of the Witch and Terrorbaum fights on SULFUR 1.1.
- Only tested with two players on one machine.

## 1.14.0 — SULFUR 1.1.1, ambushes, summon XP

Together now runs on SULFUR 1.1.1. Ambushes play out the same for everyone, and teammates' guns make sound again.

**1.14.0 is built for SULFUR 1.1.1 and won't run on 1.0.x. If you're still on SULFUR 1.0.7, stay on 1.13.0. The
network protocol changed (49 to 50), so everyone has to update to 1.14.0 together.**

**Fixed for SULFUR 1.1.1:**
- **1.13.0 logged an error every frame on SULFUR 1.1.1, even in single player.** In co-op it also broke parts of
  several boss fights for clients: the desert boss's ghost missiles, Terrorbaum's roots and warning markers, and the
  Witch, who could stay invisible in her second phase. If one part of the mod breaks like that again, the rest keeps
  working.
- **Teammates' guns made no sound** when they fired or reloaded.
- **Ambushes (new in 1.1) ran separately on each player's game.** When the host set one off, clients never saw the
  enemies, and when a client set one off, the host didn't. The host now runs every ambush, whoever triggers it, and
  everyone fights the same enemies.
- **A teammate's Arbiter or Dakota fired every round from the same barrel** on your screen, and a charged Wyatt showed
  only its first round. Each round now comes out of its own barrel, and a charged Wyatt shows all of them.
- **A weapon from a content mod showed up in a teammate's hands as the vanilla gun it's built on.** It's now shown as
  the weapon itself, with that weapon's own display model.
- **A Teslacold's death explosion could hit enemies twice** in co-op.
- **Enemies that spawn when a client walks into a trigger** (rising skeletons, for example) are checked by type again,
  not just by where they spawn.
- **Desert pikes could have different riders on each player's screen**, and threw an error when the next level
  loaded.
- **A Teslacold that died without breaking apart could stay standing** on other players' screens.
- **In Endless with shared card votes, holding fire as the cards came up could cast a vote right away.** The vote now
  waits out the same short delay the game uses.

**Fixed:**
- **Kills by a client's summons or status effects gave the weapon XP to the host.** A client's Teslacold, Cryo Snake,
  poison or burning now levels that client's weapon. With separate progress in Endless, the XP from that damage goes
  to that client too.
- **Ghost enemies going after a client spammed errors on the host every frame.** They still go after that player,
  without the errors.
- **With "tougher enemies" on, some boss adds had more health on a client's screen than on the host's** (the
  Cousin's goblins, for example).
- **If the host's data for a new level reached a client before it had finished loading, the client could miss the
  boss music.**

**Known limits:**
- Not tested in a live game yet: the Endless card vote and Endless XP, Poltergeists, ambushes other than the
  proximity and locked-room kinds, and the Terrorbaum and Witch fights on SULFUR 1.1.1. The desert boss has been
  tested.
- An Unholy Rites staff in a teammate's hands still looks like a Flicker Zip. That comes from the staff's own display
  model and needs fixing in the content mod, not here.
- Only tested with two players on one machine.

## 1.13.0 — Joining mid-level, summons, run stats

If you join or reconnect while the host is already in a level, you now see that level the way the host has it.
Cryo Snakes and Teslacold work for everyone, and the run stats count what actually happened.

**1.13.0 is still built for SULFUR 1.0.7, but the network protocol changed (48 to 49), so everyone must update to
1.13.0 together.**

**Fixed:**
- **Joining or reconnecting mid-level showed the level as it was at the start.** Enemies the host had already killed
  stood there frozen, broken crates and furniture were whole again, and doors, chests and mines didn't match. Now you
  arrive to the host's level as it is: dead enemies are gone, broken things stay broken, enemies and summons spawned
  while you were away are there, and so are the Sapper's mines. Doors and gates the host opened are open, looted
  chests and containers are empty, and a finished crypt challenge stays finished. In Endless, card chests and stations
  and XP orbs nobody has picked up are there too. Anything in a room you haven't reached yet updates when you get
  there.
- **Walking through a doorway that had already sealed a room for someone else sealed it again for everyone**, even
  after the fight there was over. A one-shot door like that now only closes once.
- **A client's Cryo Snakes and Teslacold hit nothing**, bosses included, and nobody else could see anyone's summons.
  They now fight on the host for whoever summoned them, and every player sees them.
- **The end-of-run stats were off in several ways.** Small status ticks (poison, burning) counted as nothing. A
  client's damage taken left out explosions, falls and hazards. A client's poison counted for nobody. Damage on the
  Witch counted twice. The host's killing blow could go to the player who hit the enemy before. Destructibles counted
  when nobody broke them. Numbers from a session could carry over to the next one.
- **A player who dropped and rejoined mid-run lost their stats card.** It now picks up where it left off. To recognise
  you, the game keeps a random id in a small file next to your saves (`SULFURTogether.player-key`). It's only used for
  this and isn't sent to the other players.
- **A client's poison or burning, applied while they were down or between levels, counted as the host's**, so the
  host's lifesteal fed on it and thorns hit the host (issue #25).
- **A barrel or hazard going off near a boss on a client's screen was sent to the host as that client's hit**, so the
  boss could take it twice (issue #25).

**Known limits:**
- Catching up on doors, gates, crypt challenges and Endless chests and stations hasn't been tested in a live game yet.
  Mines, chests, broken things and enemies have.
- Only tested with two players on one machine.

## 1.12.0 — Give ammo and money to a teammate

You can now hand ammo and money to the rest of your group, and items left on the ground behave properly when
someone leaves or joins.

**1.12.0 is still built for SULFUR 1.0.7, but the network protocol changed (47 to 48), so everyone must update to
1.12.0 together.**

**New:**
- **Give ammo and money** (issue #31). In a session, open the inventory and use the ammo and money rows the way the
  stash uses them: a left click drops one box of that ammo or 100 money, holding the button keeps adding more, and a
  right click drops all of it. It lands in front of you as a single pickup that pays exactly that amount to whoever
  picks it up. It doesn't slide back to you, but you can still take it back with the interact key. On a gamepad,
  use and use-all do the same. Only what's in your backpack can be given; money in the stash stays there. The
  row's tooltip shows the two actions.

**Fixed:**
- **Items on the ground could be duplicated when a session ended.** Every player kept their own copy and could pick
  it up. Now the host keeps the items when it stops hosting, and a client that leaves or loses the connection loses
  sight of the items the host has (they stay in the host's world). A client's own drops that never reached the host
  (for example, dropped while the host was in another level) stay with that client.
- **Players who joined late, reconnected or were still loading didn't see items dropped before they arrived.** When
  they reach the host's level, the host now sends them everything still on the ground there.
- **An insured item left on the floor went to every player's church**, not just to the player who dropped it.

**Known limits:**
- If the host stops hosting and starts again, items left over from the first session are only on the host's screen.
- If you give ammo or money, disconnect and rejoin, the pickup can slide back to you like a teammate's would.
- Only tested with two players on one machine. Gamepad giving hasn't been tested on a real gamepad.

## 1.11.0 — Dark Lamp companions, Foul Fate allies, More RPG items

Three things that only one player could see, two of them reported by players.

**1.11.0 is still built for SULFUR 1.0.7, but the network protocol changed (46 to 47), so everyone must update to
1.11.0 together.**

**Fixed:**
- **Companions from the Dark Lamp only showed up for the player carrying it.** Everyone sees them now, and a client's
  companion follows that client, also after the client goes down and gets back up.
- **Allies raised with the Foul Fate scroll only existed on the screen of the player who raised them.** The body now
  bursts and the ally rises for everyone, whoever landed the hits.
- **Items dropped for a teammate lost their More RPG Sulfur rolls.** A dropped item now arrives with everything
  other mods have stored on it. Picking up a teammate's drop also goes through the game's normal pickup now, so mods
  that react to pickups see it.

**Known limits:**
- With shared loot on, an item that's still lying on the ground can show different More RPG rolls on each player's
  screen, and whoever picks it up gets the rolls they saw. Fixing that needs a change in More RPG Sulfur, and we've
  asked its author about it.
- Companions and allies that were already out before you joined the level aren't sent to you.
- Only tested with two players on one machine.

## 1.10.2 — Three-player fixes, a quieter log

Fixes from a three-player group's reports, and a cleanup of the log file.

**The network protocol hasn't changed, but players on 1.10.1 and 1.10.2 can't join each other, so update together.**

**Fixed:**
- **With three or more players, a client could die on the spot instead of going down** when the host was already
  down, even though another player was still up to revive them. Only the host decides when everyone is down now.
- **Walking into the exit again while the screen was fading out could load the next level twice**, and players
  ended up in different versions of the level. The second touch is ignored now, on the host and on clients. We
  couldn't reproduce the exact timing on our own setup, so if it still happens, please report it.
- **If the last player still standing left the session, everyone who was down stayed down for good.** The host now
  waits 15 seconds for them to reconnect, then the run ends as if everyone had gone down.
- **Turning off some `.cfg` options broke co-op.** Several entries that looked like debug switches
  (`EnableReverseProbe`, `EnableGameplayEntityProbe` and a few others) actually switched off parts of the co-op
  sync. They're gone from the config file and always on.
- **After reloading the current level from the F3 panel, the next exit could be ignored for up to 30 seconds.**

**Changed:**
- **The log file is much quieter.** Lines written for every hit, enemy or generation step are off unless you turn
  them on in the `.cfg`, and an existing install has them turned off once. Level changes, fights and downed players
  are still logged, so the log is still useful in a bug report. The Unity log also no longer fills up with
  "Setting linear velocity of a kinematic body" while the F3 panel is open in a session.

## 1.10.1 — Sapper mines and St. Lucia

Two fixes for clients, both from player reports.

**1.10.1 is still built for SULFUR 1.0.7 and the network protocol hasn't changed, but players on 1.10.0 and 1.10.1
can't join each other, so update together.**

**Fixed:**
- **Mines laid by Black Guild Sappers didn't show up for clients.** Only the host had them, so a client could neither
  see them nor set them off. Everyone now has the same mines. Whoever sets one off, it goes off for everyone, and
  each player takes the blast from the mine on their own screen.
- **Beating St. Lucia gave a client nothing, and her music kept playing.** A client now gets its own reward (with
  shared loot on, it shares the host's instead), the music stops, and the kill counts toward the client's own
  progress.

**Known limits:** mines laid before you joined the level aren't sent to you, so you won't see them, and they can't
hurt you either. Only tested with two players on one machine.

## 1.10.0 — SULFUR 1.0.7, enemy hits on clients

This one is mostly fixes for clients, several of them reported by players after 1.9.0.

**1.10.0 is built for SULFUR 1.0.7. The network protocol changed (45 to 46), so everyone must update to 1.10.0
together, and everyone must run the same build of SULFUR.**

**Fixed:**
- **Some enemy attacks hit a client twice.** A client's game plays out every enemy attack on its own screen, and
  that copy of the attack could also hit the client, on top of the hit the host sent over. The Goblin Barrel Boy's
  landing was the one players noticed, but arrows and explosions did it too. Only the host's hit counts now.
- **A client couldn't parry.** Parrying an arrow or a swing showed the parry, but the client still took the damage.
  Now a parry blocks the hit, and one attack only uses up one parry.
- **Enemy explosions didn't match what a client saw.** The host decided whether an explosion hit a client, ignoring
  walls, and the host's enemy could be standing a couple of meters away from where the client saw it. Now each client
  checks enemy explosions against its own character: walls block them, and a Barrel Boy that lands next to you hits
  you.
- **Falls cost a client far more health than they cost the host.** Falling into a pit or off the map took the
  client's own fall damage and then a second, much bigger hit from the host.
- **Nobody could revive a downed player in the first level after the church.** There was no prompt, and holding the
  key did nothing.
- **A downed player could shoot again after opening the pause menu.**
- **A session that ended while you were downed left you stuck that way until the next level.** You now get back up
  where you are, with the health you had.
- **A client's church vendors never restocked.** Kills on the client didn't count toward the restock. They do now,
  assists included.

**Known limits:** only tested with two players on one machine.

## 1.9.0 — SULFUR 1.0.6, content mods and the desert

Joining a host with different content mods no longer mixes up items without warning, and the Forest and the
Desert now have the same enemies on every screen.

**1.9.0 is built for SULFUR 1.0.6. The network protocol changed (44 to 45), so everyone must update to 1.9.0
together, and everyone must run the same build of SULFUR.**

**New:**
- **Joining a host whose content differs.** Mods that add items can tell SULFUR Together what they add. If yours
  don't match the host's when you join, the connect page shows the difference and asks whether you want to join
  anyway. If you do, the items in question won't show up for the other player, but they'll never turn into some
  other item either. Mods that don't do this aren't checked.
- **For other mods:** register your content with `NetSessionRequirements`. See `Docs/SessionRequirements.md` in
  the repository.

**Fixed:**
- **Joining while the host was already heading into a level went wrong on the client.** If the host left the hub
  before a joining player had finished loading into it, that player's game could load the level several times over
  and log errors every frame until it caught up. The joining player now finishes loading the hub first and then
  follows. 1.8.0 had this too.
- **Forest ambushes gave a client enemies of its own.** If a client set off an ambush in the Forest, the enemies
  that jumped out existed only on that client's screen. They mixed in with the real ones and the host never saw
  them. An ambush now spawns the same enemies for everyone, no matter who sets it off.
- **Desert sandworm riders differed between players.** Each player's game picked the riders separately. A rider
  the host could see and kill might be invisible to a client after jumping off, and a client could end up with an
  extra rider nobody else had: it followed that player around, kept making noise and couldn't be killed until the
  next level. Everyone now gets the same riders. One side effect: a given level always has the same riders, in
  single player too.
- **A client couldn't hurt sandworm riders.** They stayed invulnerable on the client's side for the whole level.
- **A client never saw a Digga burrow or a Sticka spin.** Both now show for everyone, sound included.

**Known limits:** only tested with two players on one machine. The burrowing and spinning were checked in the
game's data but haven't been watched on a client's screen yet.

## 1.8.0 — SULFUR 1.0.6, team marks

Co-op now rewards shooting the same enemy. Hit an enemy a teammate just hit and you deal more damage, and enemies
are tougher in a session to match.

**1.8.0 is built for SULFUR 1.0.6. The network protocol changed (41 to 44), so everyone must update to 1.8.0
together, and everyone must run the same build of SULFUR.**

**New:**
- **Team marks.** Each player's gun and melee hits put their mark on an enemy for 3 seconds. Hit an enemy that
  carries a teammate's mark and you deal 50% more damage, or 75% more when two or more teammates have marked it.
  Your own mark does nothing for you. A skull above the enemy shows how many teammates are on it, and the bonus
  shows next to your crosshair while you aim at it. Explosions and damage over time don't place or use marks, and
  bosses can't be marked.
- **Tougher enemies: health.** Enemies other than bosses have more health in a session: 1.5 times with 2 players,
  1.75 times with 3 or more. Without it, focused fire would make every fight shorter than playing alone.
- **Tougher enemies: mutations.** Optional and off by default: twice as many enemies are mutated.
- **A Balance section on the connect page.** The host turns each of the three on or off there. Team marks and
  health are on by default. A change to the two "tougher enemies" settings applies from the next level.
- **Traditional Chinese.** The interface is now translated into Traditional Chinese as well, 15 languages in all.
- **For other mods:** the combat API (version 2) reports the team bonus of each hit and the marks on an enemy, and
  lets a mod show them itself. Damage Sparks and Enemy Health Bars use it. See `Docs/NetCombatApi.md` in the
  repository.

**Fixed:**
- **Rejoining a session in the same level left the other players invisible.** A client that left and joined again
  kept playing next to teammates it could not see.
- **The downed panel could be an empty box in Chinese, Japanese or Korean.** The same went for the run stats cards
  and the vote panels.
- **An enemy the host removed without killing it stayed on clients,** standing still and impossible to hit. This
  showed up with mods that spawn a unit on the host and discard it again.
- **With three or more players, the host could confuse two remote players** after one of them was downed and
  rescued. This affected mods that deal damage to a specific player, such as False Gods.
- **The Cousin could look invulnerable to a client standing outside its arena,** and its first arm was missing on
  that client until the Cousin resurfaced.

**Changed:**
- **The mod is now released under the MIT License.** Versions up to 1.7.0 were GPL v3.0.

**Known limits:** only tested with two players on one machine. The 75% bonus, the two- and three-skull icons and
the fix for three or more players have not been seen in a real session yet.

## 1.7.0 — SULFUR 1.0.5, every hit counts

A client's shots now count the way the host's do. The host settles every one of them through the game's own
damage rules, so crits, headshots, armour and enchantments behave the same for everyone, and what a hit gives
back (life steal, kills, the enemies' reactions) reaches the player who fired it.

**1.7.0 is built for SULFUR 1.0.5. The network protocol changed (39 to 41), so everyone must update to 1.7.0
together, and everyone must run the same build of SULFUR.**

**Changed:**
- **A client's hits now follow the game's damage rules.** The host used to subtract the raw number a client's weapon
  dealt. It now runs every client hit through the game's own damage calculation: critical hits, headshots and
  body-part multipliers, resistances, armoured and invulnerable parts, parries, and enchantments that trigger on
  hit — Crusader's holy damage now lands for a client too.
- **Body-part damage applies to clients.** This is a balance change: a client's shot to an arm or leg now does a
  quarter of its damage and a body shot half, exactly as for the host, while an eye shot does more. Aim matters for
  everyone now.
- **A client's boss hits are no longer credited to the host.** A client's hits on bosses, the Emperor's worm and
  spider were applied as if the host had fired them: the host's weapon could gain the experience, the host's kill
  count went up, and the host's life steal drew on them. None of that happens any more.
- **Enemy health catches up after a burst.** A client's view of an enemy's health could stay behind after a quick
  series of hits.
- **A charmed enemy follows the player who charmed it,** rather than always the host.
- **What a hit gives back now reaches a client too.** Life steal heals a client from their own hits. Their kills,
  and enemies they helped kill, count towards their own kill total. A Voodoo shot spreads one share per bullet, as
  for the host, and the organ an enemy can drop on the killing shot drops for the client who fired it.
- **Enemies react to a client's shots.** An enemy shot from cover now alerts the ones around it and comes looking,
  a hidden Snipa comes out, and the Sentinel and the Shav'Wa Warden raise their guard. Enemies that lose sight of a
  client now take cover from them, as they do from the host. A client could also shoot out a Corrupted
  Amalgamation's eyes only on their own screen; those hits now count for everyone.
- **A client sees what the host's enemies do.** A Snipa that came out on the host stayed hidden on everyone else's
  screen, and a Sentinel's or a Shav'Wa Warden's block only showed for the host. Both now show for everyone.
- **A frost enemy no longer freezes a client who hits it in melee.** It only ever did that to non-players.
- **A client's hits travel on their own network lane,** so a lost packet in a fight no longer holds up deaths and
  boss events, and the other way round.

**For mod authors:** `SULFURTogether.Api.NetCombat` reports, on a client, how the host settled each of the client's
hits — final damage, critical hit, body part, kills and assists — and tells a mod on the host when damage belongs to
a remote player. See `Docs/NetCombatApi.md` in the repository.

## 1.6.0 — SULFUR 1.0.4, and hearing each other

You can finally hear your teammates. Their gunfire, the hum of a beam weapon, melee swings and throws
all reach the other players now, Lucia and the Cousin have their music back on a client's side, and
a client waiting outside a boss room no longer sits in front of a black screen.

**1.6.0 is built for SULFUR 1.0.4. The network protocol changed (38 to 39), so everyone must update
to 1.6.0 together, and everyone must run the same build of SULFUR.** It now needs SULFUR Native UI
Lib 0.11.0, which your mod manager installs for you.

**Fixed:**
- **You can hear your teammates shoot.** Another player's bullets have always been redrawn on your
  screen, but in silence. Each shot now plays from where they are standing, with the sound the
  shooter heard: the one their weapon, caliber or ammunition calls for.
- **Beam weapons keep humming.** A teammate's beam loops while they hold the trigger and stops when
  they let go, run out, or leave the session.
- **Melee swings and throws make a sound too,** along with the smaller handling sounds of switching
  weapons. The swing itself is still not animated on a teammate: you hear it, you do not see it.
- **Lucia and the Cousin have boss music for a client.** Their music started from something only the
  host had set off, so a client often played the fight in silence. It now starts on both screens
  when the host's does, even if the client is elsewhere in the level.
- **Lucia's opening dialogue no longer comes back mid-fight.** A client entering her arena after the
  fight began could reopen it, and it locked that player's controls.
- **No more black screen outside a boss room.** Some boss fights switch off everything except their
  own room. That is safe alone, where you are always inside, but a client still outside saw nothing
  except the HUD until they entered. Outside the room you now see the level as usual, and the fight
  behaves as in the base game once you are in.
- **Chinese and other non-Latin text shows up in notifications again.** Join messages and the arena's
  "press to enter" prompt could come up blank. This was fixed in SULFUR Native UI Lib 0.11.0, which
  also stops the font of those messages from changing between sessions.
- **Missing translations filled in.** The shared loot, Endless and voting text showed in English in
  every language except Chinese and Japanese. It is now translated into all 14; Arabic, French,
  German, Italian, Korean, Polish, Portuguese, Russian, Spanish, Swedish and Turkish are machine
  translations, and corrections are welcome.
- **The client sees where Terrorbaum's falling spikes will land** again.
- **Fewer errors in the host's log.** Terrorbaum's vine rings and the Witch's rings no longer throw an
  error every frame on the host, and neither does a teammate stepping into water.

**Please report:** the boss changes touch every fight. They were played on Lucia, the Cousin and the
Witch; Terrorbaum, the Desert boss, the Emperor, the Black Guild Cardinal and the crypt challenges
have not been played through with them yet.

## 1.5.0 — SULFUR 1.0.2, out of beta

SULFUR has reached 1.0, and so has this mod: **SULFUR Together leaves Public Beta with 1.5.0.** The
full co-op run plays from start to finish; the known rough edges are listed on the mod page.

**1.5.0 is built for SULFUR 1.0.2 and does not run on 0.19.x — stay on 1.4.1 if you are still on
SULFUR 0.19.9.** The network protocol changed, so everyone must update to 1.5.0 together. The mod
now also compares the game version when a player joins and refuses the session if the two sides run
different builds of SULFUR ("Game version mismatch"): game updates renumber item data that travels
over the network, so a mixed session would quietly read one item's stats as another's.

**Fixed:**
- **A client no longer rolls its own loot.** With shared loot, the host decides what every kill and
  every broken crate drops, and the client is kept from rolling its own. SULFUR 1.0.2 renamed the
  method that does that roll, the guard stopped matching it without a single error, and a client's
  kills started dropping a second, private set of loot of its own. The guard follows the new name,
  and it now reports by name any roll it fails to cover, so a future rename cannot go unnoticed.
- **The Witch's second phase is visible on the client again.** 1.0.2 moved the real witch to a
  different place inside the game, the client could no longer find which dome holds her, and none
  of the witches showed up on its screen. The client reads her from her new place.
- **You can see the Desert boss's missiles land on your teammate again.** 1.0.2 rebuilt how those
  missiles are made, which removed what the mod used to draw them on everyone else's screen. They
  are redrawn the new way: the red marker sliding toward your teammate, the missile falling, the
  explosion — for show only, they cannot hurt you.
- **The Desert boss's intro closes for everyone.** When the host finished the opening dialogue, the
  dialogue box stayed open on the client's screen and had to be closed by hand. It now closes on both
  screens at the same time.
- **Weapon XP for clients works exactly like single-player.** A client's kill used to put its whole
  XP into the last weapon it had equipped, without Bonus XP and even into weapons already at max
  rank. The client now runs the game's own sharing: XP is split between the weapons that hit the
  enemy, Bonus XP applies, and max-rank weapons are skipped.

**Changed:**
- **In co-op, a door between rooms stays open once someone opens it.** SULFUR 1.0.2 made these doors
  swing shut by themselves a few seconds later, but each game decides that only from its own player
  and the enemies around it, so one player could find a door closed that the other saw open. While a
  co-op session is running, opened doors now stay open for everyone; playing alone, they close as
  in the base game. Trap doors that slam shut behind you still close only for the player who
  triggered them.

## 1.4.1 — SULFUR 0.19.9

SULFUR 0.19.9 rebuilt the way tracking projectiles work, and the change lands squarely on the code
that redraws another player's shots. **1.4.1 is built for SULFUR 0.19.9 and does not run on 0.19.3
or older game builds — stay on 1.4.0 for the earlier 0.19 builds. The reverse is also true: 1.4.0
is not built for 0.19.9, so if you have updated the game, update the mod.** The network protocol is
unchanged from 1.4.0, but the mod still refuses a session where the two sides run different
versions, so update together.

**Fixed:**
- **Homing shots fired by other players curve again.** Weapons with the homing property — the Typhoon
  and the Augusta among them — send their bullets after the nearest enemy. On the screen of whoever
  pulled the trigger that has always worked; on everyone else's screen the same burst is redrawn
  from scratch, and on SULFUR 0.19.9 those redrawn bullets flew straight past. The game used to
  switch tracking on by itself for any bullet that had been given a target, and 0.19.9 handed that
  job to whoever fires the shot — the mod was still waiting for the game to do it. Other players'
  homing bursts now bend toward whatever they are actually shooting at, and a burst fired with
  nothing in front of it still flies straight, as it should.

## 1.4.0 — SULFUR 0.19, and the things that freeze

SULFUR 0.19 ("Dungeons & Magic") renamed and re-signed enough of the game that 1.3.1 simply stops
working on it: none of the other player's shots are drawn at all, boss health bars never appear, and
the boss loop throws an error on every single frame. This release is the port. **1.4.0 is built for
SULFUR 0.19 and does not run on 0.18.x — if you are still on an older game build, stay on 1.3.1.**

Alongside that, the status effects that stack — Frozen above all — finally build up on both screens,
and smashing a frozen body is something you both see. **The network protocol changed (33 to 37), so
everyone must update to 1.4.0 together — a 1.3.x player cannot join a 1.4.0 session.**

**Fixed:**
- **The mod works on SULFUR 0.19.** Two of the game's methods were renamed or given new required
  arguments, and the mod called both of them on the path that redraws another player's bullets. The
  failure was total rather than partial: the error was raised the moment that code was first
  entered, so it slipped past the mod's own error handling and killed the whole message — not one
  shot fired by anyone else was ever drawn, and the boss encounter loop died on every frame of the
  session. Two more methods quietly gained an optional argument, which is enough to make a lookup by
  name fail silently; that is why boss health bars stopped appearing and stopped going away. The
  lookup now tolerates arguments being appended, so the next update of this kind will not break it.
- **The entry prompt reaches the player who is locked out.** On arenas whose entry trigger sits deep
  inside the room rather than in the doorway, brushing that trigger from outside marked you as
  already inside — permanently. The prompt to enter was then swallowed, and the host was told you
  were in the room while you stood behind the barrier. Being sealed out is now believed over a
  stray trigger.

**Added:**
- **Status effects that stack build up on both screens.** A stacking effect only ever told the other
  player about its first application, so on their screen an enemy sat at one stack forever: it never
  froze solid, never shattered, and the numbers you were both watching disagreed. Every increment is
  now carried, and whether something is frozen solid is decided in one place instead of each player
  guessing.
- **An enemy that died frozen solid is an ice statue for everyone.** It used to be a rigid statue
  for the host and collapse into a ragdoll for everyone else, because the other end had to re-derive
  "is this frozen solid" from a copy of the effect that was already melting on its own. The host now
  states it outright at the moment of death.
- **Smashing a frozen corpse is shared.** A frozen body bursting was purely local — you would shatter
  one and your teammate would still be looking at it, or shoot one that had already been cleared on
  the other screen. Either player can now break one and both of you see it go. Anything it drops
  still comes from the host, so nothing is duplicated.

**For mod authors:**
- A companion mod can now consume a world pickup through the session and name a unit it spawned, so
  its own objects and drops travel between players instead of existing on one screen.

## 1.3.1 — The Cardinal, and a door that waits for you

The Black Guild Cardinal fight had never been synced, so the two of you were not fighting the same
room. That is fixed, and while testing it the arena door turned out to slam shut on whoever was a
few steps behind — so it now waits for the whole party instead of running a stopwatch. **The network
protocol changed in this release, so everyone must update to 1.3.1 together — a 1.3.0 player cannot
join a 1.3.1 session.**

**Fixed:**
- **The Black Guild Cardinal fight is now shared.** Each player used to get a different set of
  cardinals in the alcoves: one of you would find a cardinal frozen in place and unkillable, while
  the other was being shot at by one nobody could see. The room now picks the same cardinals for
  everyone.
- **The Cardinal fight starts for both of you.** Whoever walked in started the fight only on their
  own screen. The other player's cardinals stayed asleep behind their doors and could not be hurt —
  and if that was the host, none of your shots counted at all. Either player walking in now starts
  it for everyone, with the same music and the same opening.
- **Cardinals teleport to the same alcove on both screens.** They pick a new alcove constantly, and
  each player's game was picking its own, so you were shooting at different places. Everyone now
  sees the same jump, with the same alcove door opening and the same sound.
- **A cardinal will not teleport on top of you.** The fight avoids landing on a player, but it only
  ever knew about one — so it happily dropped onto anyone else, which could fling you across the
  room. It now avoids every player.

**Changed:**
- **Boss and elite arena doors wait for the whole party.** The door used to close five seconds after
  the first player stepped in, which is barely enough time on rooms whose trigger sits in the
  doorway — the second player was routinely sealed out and teleported in instead of simply walking.
  The door now closes as soon as everyone has made it inside, and only falls back to a timer
  (fifteen seconds) if someone never arrives. Anyone still outside at that point is offered the
  entry prompt exactly as before.

## 1.3.0 — The freezes

Several unrelated things could stop the game for seconds at a time — the Emperor fight, enemies
fighting each other somewhere else, and the host sitting on the post-load screen. This release fixes
all of them, along with the arena entry prompt that put you on the wrong side of the door. The
network protocol is unchanged from 1.2.4, but everyone should still run the same version.

**Fixed:**
- **The Emperor's boss room no longer stutters.** Hosting that fight ran at roughly half the frame
  rate of single player, with a stall of well over a second every time the worm burrowed. The mod
  was doing an expensive lookup inside a physics callback, and the worm sweeps dozens of colliders
  through the arena doorway on every burrow — hundreds of those lookups inside a single physics
  step. Measured on one machine, same level, boss fighting: 53 fps with 23 stalls before, 113–118
  fps with none after, which is single player exactly.
- **You no longer freeze for seconds when enemies fight each other somewhere else.** If two enemy
  factions started shooting at each other away from you, the game could lock up for as long as
  seven seconds at a time — sometimes still going after the fight had ended. When an enemy far
  enough away has been switched off to save performance, the game refuses to animate it, and the
  complaint it raises about that turned out to cost seconds on its own. Those attacks are no longer
  replayed onto enemies that are switched off.
- **"Press to enter the arena" now puts you in the arena.** If you arrived at a boss gate late, the
  prompt teleported you to the wrong side of the door you were being let through — unable to help,
  unable to collect loot, and if anyone went down inside while you were stuck outside, the run could
  not continue. In the Emperor's cave it frequently dropped you into the ceiling instead. The host
  now decides where you land and puts you beside the player who started the fight.
- **The "you missed the entry" banner no longer sticks to your screen.** Players who had gone
  through the gate could be handed the banner anyway, and it stayed there for the rest of the level.
  It is now cleared when the fight ends, and it clears itself if you are in the arena after all.
- **The host reading the post-load screen no longer freezes everyone.** While the host sat on the
  black "press to continue" screen, no enemy anywhere would move, on anyone's screen. The level is
  now handed over to the game as soon as it is ready; the host still gets the same black screen and
  the same keypress, and is invulnerable while it is up. Enemies will be waiting for you.
- **The developer console no longer stops every enemy.** Opening it froze all enemy behaviour for
  everyone in the session, which made it unusable as a creative mode while someone else was playing.
  Enemies now keep acting while it is open.

**Added:**
- **A mod can ask whether friendly fire is on.** A companion mod that deals its own damage can now
  read the session's setting instead of deciding for itself, so it cannot hurt a teammate the
  session says is protected.

## 1.2.4 — Support for companion mods

Co-op itself is unchanged. This release only adds three small hooks that let *another* mod make its
own content work inside a session — raised while getting **False Gods** to run in co-op. The network
protocol is untouched, so a 1.2.4 session behaves exactly like a 1.2.3 one. Everyone should still run
the same version, and the same set of mods.

None of these hooks name a specific mod: SULFUR Together does not learn about any mod, it just lets a
mod say something about itself.

**Added:**
- **A mod can hand its own spawns to the host.** Enemies that a mod summons during a fight only
  existed on the screen of whoever's game created them — a boss could call in minions and one player
  would be fighting an empty room. A mod can now declare that only the host creates its units, and
  from then on they are mirrored to everyone and fought, hit, and killed like any other enemy.
- **A mod can keep its own breakables out of the shared mirror.** Destructible objects are matched
  between players by where they were created, which works for the level's own scenery but not for
  objects a mod builds at runtime and stacks in one place: breaking one could destroy an unrelated
  one on the other screen, including objects still flying through the air, so crates burst in
  mid-air and loot appeared in a run where nobody had fired. A mod can now exclude its own objects
  and replicate them itself.
- **A mod can ask whether a player is out of the fight.** A mod that picks its own targets could
  keep attacking someone who was already down — hitting a helpless player, and wasting attacks that
  should have gone to whoever could still fight back. It can now ask, and leave a downed player
  alone.

## 1.2.3 — Desert crypt co-op

The desert crypt — the locked room with the key and the timed trial — now works in co-op from the
door to the reward room. Before this, only the player carrying the key could get in, the two sides
were given different trials, and finishing one could leave someone shut in. This release changes
the network protocol, so everyone in a session must update together.

**Fixed:**
- **You can no longer be shut inside the crypt after finishing it.** Stepping on the crypt's exit
  was mistaken for entering a sealed combat room, so the way out was closed again a few seconds
  later — with nothing that could ever reopen it. Whoever had not already stepped through was
  trapped for the rest of the level. Room exits are no longer treated as arena seals.
- **The crypt key door now opens for everyone.** Only one key exists in a run, and the door opened
  only for the player who used it — everyone else walked into an invisible wall and could never
  enter. The door now opens on every screen, and nobody else needs a key.
- **Both players now get the same trial.** The trial was picked from unsynced randomness, so one
  player could be hunting chickens while the other was killing enemies in the same room. The trial
  is now decided by the level seed, like the rest of the level.
- **Crypt enemies are now run by the host.** Each side used to spawn its own, so the same spot
  could hold a different enemy for each player. When the host killed one, the other player's enemy
  did not die — it just lost its AI and stood there. Crypt enemies are now spawned once by the host
  and mirrored, so a kill lands for everyone.
- **The reward room now opens for everyone.** Completing the trial opened the reward room — which
  holds the way out — only for the host. Everyone now gets it.
- **A failed trial is now shared.** A failure used to punish only the host. Now the whole group
  fails together.
- **The trial progress bar is now visible to everyone.** Only the host could see what the trial was
  or how long was left. The bar now shows on every screen, in your own language.
- **The Protect trial's altars are now visible to everyone.** The altars you have to defend — and
  their highlight — only appeared for the host, leaving everyone else with nothing to protect.
- **The statue at the crypt entrance no longer slides around.** It could be mistaken for an enemy
  and dragged across the room by whatever that enemy was doing.

## 1.2.2 — Desync, desert and status-effect fixes

A round of sync fixes from player reports: repeated maps, the loading-screen desync, invisible
ghosts, and enemies that ignored a status effect. This release changes the network protocol, so
everyone in a session must update together.

**New:**
- **The four-player limit is gone.** Sessions no longer cap the number of players — a fifth player
  used to sit on "joining" forever, on both Steam and Direct IP. There is no artificial limit now;
  the practical ceiling is your host's connection and CPU.

**Fixed:**
- **Levels no longer repeat for a player who joined a host.** After following the host into a level
  once, that player's own later levels were all generated from the host's old seed, so the same map
  kept coming back. Each level now rolls a fresh layout again.
- **Walking ahead while someone is still on the loading screen no longer desyncs the run.** If a
  player was sitting on the "press to continue" screen and someone else took the exit, players,
  map and enemies would drift apart until the next level reset it. That screen is now handled as
  its own state: the waiting player is led along properly, and the abandoned loading step is shut
  down instead of running its ending against the level that replaced it.
- **Ghosts are no longer invisible to other players.** Ghost enemies picked their species from
  unsynced randomness, so two out of three times the host and the other players disagreed about
  what a ghost was — the enemy stayed invisible on one side while still attacking. Ghost species
  now follows the level seed like the rest of the level does.
- **Status effects from a weapon enchantment now actually affect the enemy.** A Petrification
  enchantment used by anyone but the host would show the petrified look and shatter effect while
  the enemy kept walking. Status effects are now applied on the host, for every player, and are
  shown on everyone's screen — including effects the host applied, which used to be invisible to
  the others.
- **Desert sandworms no longer throw players out of the map or freeze the game.** The ambushing
  sandworms in the desert are now run by the host and mirrored properly: they emerge and land the
  same way for everyone, standing on a landing spot no longer launches you across the level, their
  riders are no longer fought over by two machines, and the frame-long freezes around them are
  gone. A non-host player can also trigger a sandworm ambush now.

## 1.2.1 — Endless boss fixes

Fixes for Endless Mode bosses in co-op. Updating is recommended for everyone in a session.

**Fixed:**
- **Endless bosses can now be fought in co-op.** A boss could die almost the instant it appeared:
  a second player's shots were bypassing the boss's entrance invulnerability, so a strong weapon
  could kill it before its fight even started and the stage would just move on. Bosses now stay
  invulnerable through their intro exactly as they do in single-player, so the fight begins properly.
- **Fixed a duplicate and leftover boss health bar in Endless.** A second health bar could appear
  during a boss fight and stay stuck on screen into later stages. Endless bosses now show a single
  health bar that clears correctly when the boss dies.

## 1.2.0 — Endless Mode co-op

Endless Mode can now be played in co-op. Both players share the same arena, waves, and
enemies (the host runs the world), and the host chooses whether each player progresses
independently — keeping their own XP, level, and cards — or shares one progression track
with a group card vote. This release also fixes several multiplayer sync problems.
All players must update to the same version before joining the same session.

**New:**
- **Endless Mode co-op — Independent progression.** Endless Mode now stays in sync between
  players: everyone shares the same arena, waves, and enemies (the host runs the world), while
  each player keeps their own XP, level, and card picks. Experience is awarded to whoever killed
  an enemy — the reward orb flies straight to the killer, even on a long-range shot — and the host
  can choose whether the kill credit goes to the player who dealt the *first* hit or the *last* hit
  (default: last hit). Leveling up no longer freezes the game for the other player: the world keeps
  running while you pick your card, and you stand safely still (invulnerable, and enemies stop
  targeting you) until you choose. Enemies also pick their target by distance now, so they no longer
  all pile onto the host.
- **Endless Mode co-op — Shared progression card vote.** In Shared mode both
  players now see the same floating cards on level-up and **vote together** on which one to take:
  aim at a card and fire to cast your vote, and your name is stamped onto the card you picked (your
  own stamp in gold, teammates' in red). The most-voted card wins — ties are broken by the host — and
  the chosen card is applied for everyone. There's no timer until someone casts the first vote, so
  you can take your time discussing. You can also vote to **Skip** or **Reroll** — a Skip gives each
  player their pass reward, and a winning Reroll deals a fresh set of cards for everyone to vote on
  again (the reroll card is unavailable once your shared rerolls run out). You can also **vote to
  banish** a card you don't want — aim at its dismiss button and fire; it counts as your one vote,
  competing with everyone's picks. If a banish wins, that card is removed for everyone (spending one
  shared banish) and you vote again on the rest. You can **change or cancel** your vote at any time
  by re-selecting, and the countdown only runs once at least one vote has been cast.
  In Shared mode you also level from **one shared XP pool** — everyone levels together — and the
  rewards a card drops into the world (loot, companions, shops, chests, and service stations) are
  shared too: single objects both players see in the same place, rather than a separate copy on
  each screen. (Shop purchases and service-station stock stay per-player for now.)

**Fixed:**
- **The Cousin boss fight no longer freezes every player after the boss dies.** In co-op the
  boss could lock all other players in place once it was defeated; the fight now ends cleanly
  for everyone.
- **Fixed a level-generation desync when two players reach an exit at the same time.** Taking an
  exit while the host was already changing levels could build the level twice and leave players
  in differently-shaped copies of the same map. The duplicate transition is now suppressed.
- **A player who falls behind during a level change now catches up to the host's level** instead
  of getting stuck or reloading a different version of the level.
- **Steam joins are faster and more reliable.** Joining by Steam ID no longer requires the host
  to press *Invite Friends* first, connects noticeably faster, and fails quickly instead of
  hanging on a bad attempt. — https://github.com/ryuka-dev/SULFUR-Together/issues/7
- **Fixed hosting from the hub a second time failing to bring joiners in.** After hosting,
  closing the room, and hosting again from the hub, joining players could be left behind; the
  host now keeps the level-generation information it needs to pull them to the hub.

**Polish:**
- **Join flow.** A **"Connecting to host…"** notification now appears on every way of joining, the
  "linked" notification no longer fires the moment you press the button, and if a joined player
  hasn't linked to the host a hint shows the key to press instead of silently leaving them on
  their own map.

**Known issues:**
- In Shared Endless Mode, a level-up card can occasionally show the wrong artwork or text on one
  player's screen. The vote and the reward you receive are always correct — only that card's
  appearance is affected. — https://github.com/ryuka-dev/SULFUR-Together/issues/16
- The known issues from previous releases still apply (occasional enemy snapping, boss desyncs
  when a client loads ahead, unsynced blood/particles/sounds, and 4+ players untested).

## 1.1.1 — Co-op fixes and polish

A small update with multiplayer fixes and quality-of-life improvements.
All players must update to the same version before joining the same session.

**Fixed:**
- **Players now stay together in non-standard levels.** When the host loaded a level
  that isn't one of the normal story chapters — such as a developer/debug level opened
  from the dev menu — other players could be left behind on a different map. The
  follow-the-host logic now covers these levels too.
- **Reviving a downed teammate is more forgiving.** The *Hold [E]* prompt now appears as
  soon as you are in range (from a slightly larger distance), and briefly releasing the
  key — or tapping it — no longer resets the progress to zero, so the revive fills up
  reliably.

**New:**
- **Shared damage numbers on the practice target dummy.** Damage dealt to the ChurchHub
  target dummy now shows its flying numbers and running total to every player, including
  hits dealt by other players.

**Polish:**
- Dropped items now glide smoothly into their resting spot for other players instead of
  snapping into place.

## 1.1.0 — SULFUR 0.18.3 support, shared loot, and fixes

This update makes SULFUR Together compatible with **SULFUR 0.18.3 (Qiosk's Plenty)**,
adds optional **shared world loot**, and fixes several multiplayer problems.
All players must update to the same version before joining the same session.

**New:**
- **Shared world loot (optional, chosen by the host).** Turn on *Shared loot* on the
  connect page and enemy, crate, chest, and hatbox/register loot is shared — the host rolls
  it and the first player to grab each item takes it. Off by default (each player keeps
  their own loot, as before).
- **Developer mode is now host-gated.** It is a session setting that only turns on when
  every player has dev access or a session vote passes, so a single player can no longer
  force it on for everyone. — https://github.com/ryuka-dev/SULFUR-Together/issues/8
- **Inter-chunk doors are synced.** The hold-to-open doors added in SULFUR 0.18 now open
  for everyone when one player opens them.
- **Thrown knives are visible to other players** — you can see the knife fly and stick. —
  https://github.com/ryuka-dev/SULFUR-Together/issues/10
- **External mod channel.** A public API so other mods can send data over the co-op session
  and read basic session info.

**Fixed:**
- **Updated for SULFUR 0.18.3 (Qiosk's Plenty).** Re-bound the damage/hit chain, fixed a
  host-side enemy-AI freeze, and reconnected hooks the update renamed — combat, enemy
  deaths, and the client→host hit path work again on the new game version.
- **Dropped items could become permanently un-collectable for everyone** — fixed. —
  https://github.com/ryuka-dev/SULFUR-Together/issues/11
- **Dropped items now rest in the same place for everyone** and no longer pile into an
  indistinguishable tower.

**Known issues:**
- With shared loot on, the food/material hatbox and cash-register *open animations* do not
  replay on other players' screens (the loot itself is correct and shared). —
  https://github.com/ryuka-dev/SULFUR-Together/issues/14
- The 1.0.0 beta known issues below still apply (occasional enemy snapping, boss desyncs
  when a client loads ahead, unsynced blood/particles/sounds, 4+ players untested).

## 1.0.1 - Bugfix update

This update fixes several multiplayer sync problems found in the first public beta.
All players must update to the same version before joining the same session.

**Fixed:**
- Fixed client poison/fire ground hazards causing excessive duplicate damage.
- Synced throwable landing effects such as poison, fire, and explosions across peers.
- Synced in-flight throwable visuals so other players can see where grenades and flasks are thrown.
- Fixed client weapon XP not being credited on kills.
- Fixed one-shot trigger spawns creating separate local encounters for each player.
- Fixed goblin civilians briefly playing spearman attack animations on clients.

## 1.0.0 — Version 1.0, Public Beta

First public **Beta** of **SULFUR Together**, a co-op multiplayer mod for SULFUR.

This is a public test build. The core loop works end-to-end, but many systems are
still being polished — expect rough edges. Every player must run the **same version**
of SULFUR and of SULFUR Together.

**New since the early preview:**
- **In-game connect menu** — set up and join sessions from Options → *SULFUR Together*.
  No more editing config files.
- **Steam connectivity** — invite friends / join by Steam ID, no port forwarding needed
  (works alongside Direct IP).
- **Direct IP** — host shows its LAN address; clients join with address + port + key.
- **14-language localization** for all on-screen text (via SULFUR Native UI Lib).
- **Friendly fire** as a host-authoritative session setting.
- **End-of-run stats cards** on the return-to-hub screen.
- **Join / leave toasts** and a live player list.

**Working:**
- Host-authoritative networked sessions over LiteNetLib.
- Synced level generation / seeds and scene transitions.
- Remote player proxies, held weapons, and projectiles.
- Enemy state mirroring; host-authoritative enemy damage, deaths, and ranged attacks.
- Downed / revive / death co-op flow with an on-screen rescue prompt.
- Boss-encounter authority for several bosses (Cousin, Witch, Lucia, Desert boss, …).
- Synced destructibles and world item drops.
- Independent per-player character, inventory, equipment, progression, and save.
- No-pause multiplayer (the world keeps running while menus are open).

**Known issues:**
- Clients that load a boss level ahead of the host can desync (e.g. Cousin "infinite dialogue").
- Some enemies may briefly snap, teleport, or animate incorrectly.
- Bosses beyond the tested set may have gameplay-affecting sync problems.
- Blood, particles, sounds, and some animations are not always synchronized.
- Sessions with 4+ players are untested; 2 players is the most predictable.

**Dependencies:** BepInEx 5, SULFUR Native UI Lib 0.10.1 (both installed automatically
through Thunderstore / Gale).

> ⚠️ Public Beta — expect bugs. Back up your saves. Report issues on GitHub (not
> Thunderstore, which has no bug tracker). Host and all clients **must run the same mod version**.
