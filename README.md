# SCO Studio

Reads the scripts (`.sco`) of the PC version of Grand Theft Auto IV and its episodes as C-style code, and compiles
scripts of your own that the game can load.

## Put a script in the game

1. Run `ScoStudio.exe`. It finds the game. If it does not, use **File > Game folder**.
2. Open your script (`.ivs`) with **File > Open**, or start from **File > New > Starter menu**. SCO Studio opens the same script the next time.
3. Close GTA IV and press **Install in game**.
4. Start GTA IV and load a single-player game. The script starts by itself.

A ready-made script (`.sco`) can be installed the same way: open the file and press **Install in game**. Scripts made for the
consoles open too. SCO Studio renumbers their natives for your game, and says so if one uses natives the game does not have. It
cannot tell whether a script made for another version will behave.

One script can be installed at a time. Installing another replaces it. **Script > Remove from game** puts everything back.

**Extra scripts.** If there is a folder called `extra scripts` next to the script, its `.sco` files are installed too, under
their own names, for the script to start. Installing again replaces them with what is in the folder then. A script is left
out, and named in a list, when it uses natives the game does not have or has the name of one of the game's own scripts.

Mistakes are listed while you type. **Help > Language guide** explains the language ([docs/language.md](docs/language.md)).

### What installing changes

`common/data/cdimages/script.img` of the game you install into, and `dinput8.dll` and `scostudio_limit.txt` in the game folder when there are extra scripts. Our script takes the place of `ambdebug.sco`, a leftover developer script that
does nothing in the released game. `main.sco` gets a few instructions that keep it running, in a new game and after loading a
save. They replace developer messages and move nothing else, so saves keep working with and without the script.

The game copies a script's statics to the start of its stack, so a script with many statics needs a bigger stack. The
game makes all stacks when it starts, in pools of fixed sizes, and SCO Studio starts the script with the smallest of
1024, 2024 or 4080 words that leaves 768 words free beyond the statics. Nothing in the game itself asks for these sizes. A script whose statics do not fit
in 4080 words is refused. The original
archive is kept next to it as `script.img.scostudio-backup`. The new archive is written to a separate file and checked before it replaces the old one.

### How many extra scripts fit

GTA IV sets aside room for 600 scripts when it starts, and its own archives hold 388 of them. Every script the game loads
counts, including the ones in `script_network.img`. The Ballad of Gay Tony and The Lost and Damned load GTA IV's scripts as well as their own, so
their own take room too (a script with the same name as one of GTA IV's counts once). SCO Studio counts what the game loads, keeps 10 free, and adds extra scripts
in the order of `order.txt` in the folder (then by name), and says which were left out.

`GTAIV.exe` is never changed. The game closes itself when that file is changed, so an earlier version of SCO Studio that raised
the number in the file made the game quit. Installing with this version puts the original back from `GTAIV.exe.scostudio-backup`.

**The limit plugin.** To hold more than 600 scripts SCO Studio puts a small plugin in the game folder, `dinput8.dll`, which the
game loads when it starts (this is how script hook style mods work). In memory, and only inside `GTAIV.exe` version 1.2.0.59, it changes the two places that
set aside room for 600 scripts, so the game sets aside room for more. The number is read from `scostudio_limit.txt` next to it,
and what it did is written to `scostudio_limit.log`. If the bytes are not what it expects, it changes nothing.
Its source is in [plugin](plugin) (`build.cmd` builds it; it needs the Visual Studio C++ tools). **Script > Remove from game** takes it out again once
no extra scripts are left in any game. If another mod already uses `dinput8.dll`, SCO Studio leaves it alone and keeps to 600.

**The same scripts in every game.** When the extra scripts are installed, SCO Studio gives GTA IV, The Ballad of Gay Tony and The Lost and Damned the **same**
ones, so you can switch between the games without installing again. The number is what the game with the least room allows,
which is The Lost and Damned: it loads 525 scripts of its own and GTA IV's. With the plugin that is **272** (797 scripts in all, which is what The Lost and Damned loads). Install into
each game once, under **Script > Install into**.

**Why 272 and not more.** The plugin raises the first limit, and 272 extra scripts have loaded in GTA IV, The Ballad of Gay Tony and The Lost and Damned (660, 774 and
797 scripts in all). With all 278 the game crashed some of the time, once with a heap corruption error, and that has not been explained, so SCO Studio does not go beyond what has been tried.
The game also sometimes closes within seconds of starting; starting it again has always worked. Without the plugin the numbers are about 202 for GTA IV, 88 for The Ballad of Gay Tony and 65
for The Lost and Damned.

This works for GTA IV and for both episodes. Each has its own script archive and its own installed copy, and its scripts carry the game's own signature,
which an episode needs (a script with another one makes the episode crash at its loading screen). The Lost and Damned has no ambDebug, so the script takes the place of `creator_debug` there.

Keep modified game files out of multiplayer.

## Read the game's scripts

- Pick a game or episode at the top left and a script below it. **Show assembly** (F4) shows the raw instructions.
- **Search inside scripts** lists only the scripts that use some text, for example `DRAW_RECT`. This is the quickest way to
  see how a native is used.
- A clicked script replaces the last one; double-click to keep its tab.
- You can also open or drop in a single `.sco` or `.img` file.

The archive key is taken from your own `GTAIV.exe` when needed and is not stored.

## Build

Needs the .NET 10 SDK, with no other packages.

    dotnet publish src/App -c Release -o dist

On the command line, `dotnet run --project src/Cli` lists commands for compiling and decompiling.

## Reading the output

| In the code | Meaning |
|---|---|
| `p_0`, `l_0`, `s_0`, `g_0` | parameter, local, static (kept while the script runs), global (shared by all scripts) |
| `x.f_4`, `p->f_4` | word 4 of a structure; a word is 4 bytes |
| `a[i /*10*/]` | array whose elements are 10 words each |
| `vec3`, `struct23` | a value of 3 or 23 words |
| `sub_1A2B` | function at code offset 0x1A2B |
| `unk_0x1234ABCD` | a native whose name is not in `data/natives.txt` |
| `STR_COPY(dst, src, 16)` | built-in text operation on a 16-byte label |
| `REF_XPROTECT` | PC-only scrambling of sensitive values such as scores |

Original names, comments and types are not stored in a `.sco`. Types are guessed from use and can be wrong. The output is
for reading: it is not meant to go through a C compiler unchanged. `&&` and `||` always evaluate both sides in the game.

## Checking it

    dotnet run --project tests/Core -- "<GTAIV folder>" [ready-made.sco]
    dotnet run --project tests/App -- "<GTAIV folder>"
    dotnet run --project src/Cli -- verify "<GTAIV folder>"

- `tests/Core` compiles small scripts and runs them in a simulator of the game's script machine, then plays through the
  starter menu with pretend key presses. It also installs to and restores a copy of the archive.
- `tests/App` drives the window: typing, undo, error list, installing to a copy, browsing and searching.
- `verify` decompiles every script in the game and confirms that each call and write appears exactly once. It then walks the
  bytecode and the output with the same random branch choices and compares the order of events.

None of them write to the game folder. They cannot show how a script behaves in the game itself.

## SCO details missing from the GTAMods wiki page

- Opcodes 69-72 (text labels) are 2 bytes long, not 1. The second byte is the size of the destination in bytes.
- Opcode 78 (`refxprotect`) leaves its pointer on the stack when bit 1 of the flags is set.

## Credits

Format: the [GTAMods wiki](https://gtamods.com/wiki/SCO). Native names: the tables in
[SparkIV](https://github.com/ahmed605/SparkIV) and [SCO ToolBox](https://github.com/Flitskikker/SCO-ToolBox).
SparkIV is GPL; no code from it is used here.
