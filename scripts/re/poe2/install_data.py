"""Writes every data/poe2 file the servers need from the installed game, for an installed server (no sources, no .NET SDK):

    POE2_BUNDLES=<Bundles2> POE2_STEAMDUMP=<steamdump.exe> POE2_LEVELGEN=<levelgen.exe> python install_data.py [--keep]

The generators run one after another in this process, so each table is read once and one steamdump stays open;
server_objects, which waits for the level generator, runs at the same time in its own. Prints "<done>/<total> <name>" as
each one ends (the launcher shows it) and stops at the first that fails. The files taken out of the game
(Tools/re/out/poe2) are removed at the end; --keep leaves them."""
import contextlib
import os
import runpy
import shutil
import subprocess
import sys
import time
import traceback

HERE = os.path.dirname(os.path.abspath(__file__))
REPO = os.path.dirname(os.path.dirname(os.path.dirname(HERE)))
# Each one after those whose files it reads.
STEPS = ["experience_levels", "passives", "mods", "buffs", "quests", "chests", "stash_layouts", "item_types", "gems",
         "bosses", "monster_varieties", "monster_hit_types", "monster_mods", "monster_skills", "animation_clips", "player_clips"]
APART = "server_objects"


def main():
    logs = os.path.join(REPO, "logs", "datos")
    for folder in (logs, os.path.join(REPO, "data", "poe2"), os.path.join(REPO, "data", "tables")):
        os.makedirs(folder, exist_ok=True)
    total, done = len(STEPS) + 1, 0
    print(f"0/{total}", flush=True)
    apart_log = open(os.path.join(logs, f"{APART}.log"), "w", encoding="utf-8")
    apart = subprocess.Popen([sys.executable, "-X", "utf8", os.path.join(HERE, f"{APART}.py")], stdin=subprocess.DEVNULL,
                             stdout=apart_log, stderr=subprocess.STDOUT, cwd=REPO,
                             # its own copy of the files: both would write the same ones at the same time
                             env=dict(os.environ, POE2_CACHE=os.path.join(REPO, "Tools", "re", "out", "poe2-aparte")))
    keep = "--keep" in sys.argv
    sys.argv = sys.argv[:1]
    for name in STEPS:
        start = time.time()
        with open(os.path.join(logs, f"{name}.log"), "w", encoding="utf-8") as log:
            try:
                with contextlib.redirect_stdout(log), contextlib.redirect_stderr(log):
                    runpy.run_path(os.path.join(HERE, f"{name}.py"), run_name="__main__")
            except SystemExit as e:
                if e.code not in (None, 0):
                    apart.kill()
                    sys.exit(f"{name}: {e.code}")
            except Exception:
                apart.kill()
                sys.exit(f"{name}: {traceback.format_exc()[-1500:]}")
        done += 1
        print(f"{done}/{total} {name} {time.time() - start:.0f}s", flush=True)
    start = time.time()
    if apart.wait():
        sys.exit(f"{APART}: " + open(apart_log.name, encoding="utf-8", errors="replace").read()[-1500:])
    print(f"{total}/{total} {APART} +{time.time() - start:.0f}s", flush=True)
    import dat
    dat.extractor.close()
    if not keep:
        shutil.rmtree(os.path.join(REPO, "Tools", "re", "out"), ignore_errors=True)


if __name__ == "__main__":
    main()
