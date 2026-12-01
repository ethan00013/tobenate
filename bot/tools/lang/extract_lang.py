"""
the game's own english for the messages the bot reads in chat (deaths, chat formats, joins, whispers, command
replies, advancements), from the client jar's en_us.json, into bot/data/lang.json.

usage: python -I extract_lang.py <client.jar> <bot/data>
"""
import json, os, sys, zipfile

PREFIXES = ("chat.", "death.", "multiplayer.", "commands.", "argument.", "advancements.", "entity.minecraft.",
            "item.minecraft.", "block.minecraft.", "gameMode.", "effect.minecraft.")

def main():
    jar, out = sys.argv[1], sys.argv[2]
    with zipfile.ZipFile(jar) as z:
        lang = json.loads(z.read("assets/minecraft/lang/en_us.json").decode("utf-8"))
    keep = {k: v for k, v in lang.items() if k.startswith(PREFIXES)}
    with open(os.path.join(out, "lang.json"), "w", encoding="utf-8") as f:
        json.dump(keep, f, ensure_ascii=False, separators=(",", ":"), sort_keys=True)
    print(f"{len(keep)} of {len(lang)} strings -> {os.path.join(out, 'lang.json')}")

if __name__ == "__main__":
    main()
