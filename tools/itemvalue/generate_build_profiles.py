"""Write build_profiles.json: which item mods the most-played builds want, per slot.

Ladder shares: poe.ninja PoE2 "Conquerors of Wraeclast" (2026-12-14, 116,288 characters).
Stat priorities: MetaBot's 1.0 build pages (weapon class, defences, ordered stats), cross-checked with
poe-vault's per-slot affix tables (boots need movement speed, body armour wants spirit, +levels on amulets).
The numeric weights are our own reading of those orderings, NOT published numbers. Edit and re-run per patch.
The dashboard's "Update builds" button refreshes shares and guides at run time (BuildGuides.cs).

Usage: python generate_build_profiles.py <poe2_item_tiers.json> <out build_profiles.json>
"""
import fnmatch, json, sys

tiers = json.load(open(sys.argv[1], encoding="utf-8"))
types = {m[0] for m in tiers["mods"].values()}

GROUPS = {
    "Life": ["IncreasedLife"],
    "LifePct": ["MaximumLifeIncreasePercent"],
    "LifeHybrid": ["LocalIncreased*AndLife"],
    "DefPct": ["LocalEvasionRatingIncreasePercent", "LocalPhysicalDamageReductionRatingPercent", "LocalEnergyShieldPercent",
               "LocalArmourAndEnergyShield", "LocalArmourAndEvasion", "LocalEvasionAndEnergyShield", "LocalArmourAndEvasionAndEnergyShield"],
    "DefFlat": ["LocalEvasionRating", "LocalPhysicalDamageReductionRating", "LocalEnergyShield", "LocalBase*", "LocalIncreased*AndBase"],
    "Deflect": ["EvasionAppliesToDeflection"],
    "ArmourEle": ["ArmourAppliesToElementalDamage"],
    "EvaGlobal": ["EvasionRating", "GlobalEvasionRatingPercent"],
    "EsGlobal": ["EnergyShield", "GlobalEnergyShieldPercent"],
    "ArmGlobal": ["PhysicalDamageReductionRating", "GlobalPhysicalDamageReductionRatingPercent"],
    "Res": ["FireResistance", "ColdResistance", "LightningResistance", "AllResistances"],
    "Chaos": ["ChaosResistance"],
    "MaxRes": ["MaximumElementalResistance", "MaximumFireResist", "MaximumColdResist", "MaximumLightningResistance", "MaximumChaosResistance"],
    "Block": ["LocalIncreasedBlockPercentage"],
    "Str": ["Strength", "AllAttributes"], "Dex": ["Dexterity", "AllAttributes"], "Int": ["Intelligence", "AllAttributes"],
    "AnyAttr": ["Strength", "Dexterity", "Intelligence", "AllAttributes"],
    "Move": ["MovementVelocity", "MovementVelocitySlowPotencyHybrid"],
    "Spirit": ["BaseSpirit"],
    "Rarity": ["ItemFoundRarityIncrease", "ItemFoundRarityIncreasePrefix"],
    "AtkSpeed": ["IncreasedAttackSpeed", "LocalIncreasedAttackSpeed"],
    "PhysPct": ["LocalPhysicalDamagePercent"],
    "PhysHybrid": ["LocalIncreasedPhysicalDamagePercentAndAccuracyRating"],
    "PhysFlat": ["PhysicalDamage", "LocalPhysicalDamage"],
    "FireFlat": ["FireDamage", "LocalFireDamage"], "ColdFlat": ["ColdDamage", "LocalColdDamage"],
    "LightFlat": ["LightningDamage", "LocalLightningDamage"],
    "EleAtk": ["IncreasedWeaponElementalDamagePercent"],
    "Crit": ["CriticalStrikeChance", "LocalCriticalStrikeChance", "AttackCriticalStrikeChance"],
    "CritDmg": ["CriticalStrikeMultiplier", "LocalCriticalStrikeMultiplier", "AttackCriticalStrikeMultiplier"],
    "MeleeLvl": ["GlobalIncreaseMeleeSkillGemLevel*"], "ProjLvl": ["GlobalIncreaseProjectileSkillGemLevel*"],
    "TrapLvl": ["GlobalIncreaseTrapSkillGemLevel*"], "MinionLvl": ["GlobalIncreaseMinionSpellSkillGemLevel*"],
    "SpellLvl": ["GlobalIncreaseSpellSkillGemLevel*"], "FireLvl": ["GlobalIncreaseFireSpellSkillGemLevelWeapon"],
    "ElemLvl": ["GlobalIncrease*SpellSkillGemLevelWeapon"],
    "TrapMods": ["TrapCooldownRecoveryWeapon", "TrapGlobalLimit"],
    "Leech": ["LifeLeechPermyriad", "LifeLeechLocalPermyriad"],
    "FirePct": ["FireDamagePercentage"], "LightPct": ["LightningDamagePercentage"], "ChaosPct": ["IncreasedChaosDamage"],
    "BowDmg": ["DamageWithBowSkills"], "Pierce": ["ChanceToPierce"], "Arrow": ["AdditionalArrowChanceCanExceed100%"],
    "Ammo": ["AdditionalAmmo"], "Ailment": ["DamagingAilmentEffect"],
    "MoreSpell": ["StaffMoreSpellDamage", "WandMoreSpellDamage", "FocusMoreSpellDamage"],
    "MoreSpellHybrid": ["StaffMoreSpellDamageManaHybrid", "WandMoreSpellDamageManaHybrid"],
    "SpellDmg": ["SpellDamage"], "GainFire": ["DamageGainedAsFire"],
    "GainAny": ["DamageGainedAsFire", "DamageGainedAsCold", "DamageGainedAsLightning"],
    "Cast": ["IncreasedCastSpeed"], "SpellCrit": ["SpellCriticalStrikeChance", "SpellCriticalStrikeMultiplier"],
    "Mana": ["IncreasedMana", "MaximumManaIncreasePercent"], "ManaRegen": ["ManaRegeneration"],
    "SpiritPct": ["LocalIncreasedSpiritPercent"], "SpiritMana": ["LocalIncreasedSpiritAndMana"],
    "AllyDmg": ["AlliesInPresenceAllDamage"], "AllySpeed": ["AlliesInPresenceIncreasedAttackSpeed", "AlliesInPresenceIncreasedCastSpeed"],
    "AllyCrit": ["AlliesInPresenceCriticalStrikeChance", "AlliesInPresenceCriticalStrikeMultiplier"],
    "MinionLife": ["MinionLife"],
}

def expand(group):
    out = set()
    for pat in GROUPS[group]:
        hit = fnmatch.filter(types, pat) if "*" in pat else ([pat] if pat in types else [])
        if not hit: raise SystemExit(f"{group}: no mod type matches {pat}")
        out |= set(hit)
    return out

# Wants shared by life builds; "armour" = body/helmet/gloves/boots, "jewel" = ring/amulet/belt.
def life(defs, attr, body_spirit=2, chaos=2, extra=None):
    glob = {"dex": "EvaGlobal", "int": "EsGlobal", "str": "ArmGlobal"}
    s = {
        "armour": {"Life": 3, "LifeHybrid": 2, "DefPct": 2, "DefFlat": 1, "Res": 2, "Chaos": chaos, attr: 1},
        "jewel": {"Life": 3, "Res": 2, "Chaos": chaos, attr: 1, "Rarity": 1, **{glob[d]: 1 for d in defs}},
        "body_armour": {"Spirit": body_spirit}, "helmet": {"Rarity": 1}, "gloves": {"Rarity": 1},
        "boots": {"Move": 6, "Rarity": 1}, "amulet": {"LifePct": 2},
    }
    if "dex" in defs: s["body_armour"]["Deflect"] = 1; s["helmet"]["Deflect"] = 1
    if "str" in defs: s["body_armour"]["ArmourEle"] = 1
    for slot, w in (extra or {}).items(): s.setdefault(slot, {}).update(w)
    return s

PHYS_W = {"PhysPct": 4, "PhysHybrid": 3, "PhysFlat": 3, "AtkSpeed": 3, "Crit": 1, "CritDmg": 2}
PHYS_CORE = ["PhysPct", "PhysHybrid", "PhysFlat"]
ELE_W = {"LightFlat": 2, "FireFlat": 2, "ColdFlat": 2, "EleAtk": 2}

BUILDS = [
  dict(name="Master at Arms", share=18.8, defence=["str", "dex"], weapons=["sword+two_hand_weapon"], core=PHYS_CORE,
       slots=life(["str", "dex"], "Str", extra={
         "weapon": {**PHYS_W, "LightFlat": 3, "MeleeLvl": 3, "Leech": 1},
         "gloves": {"AtkSpeed": 3, "PhysFlat": 2, "LightFlat": 1, "Leech": 2, "CritDmg": 1},
         "ring": {"PhysFlat": 2, "LightFlat": 1, "Leech": 1}, "amulet": {"MeleeLvl": 5, "CritDmg": 1}})),
  dict(name="Infiltrator", share=12.3, defence=["dex", "int"], weapons=["trap"],
       core=PHYS_CORE + ["TrapLvl", "FireFlat", "EleAtk"],
       slots=life(["dex", "int"], "Dex", body_spirit=3, extra={
         "weapon": {"TrapLvl": 4, "PhysPct": 3, "PhysHybrid": 2, "PhysFlat": 3, "FireFlat": 3, "LightFlat": 2, "ColdFlat": 2, "EleAtk": 3, "TrapMods": 3, "Crit": 1, "CritDmg": 1},
         "gloves": {"FireFlat": 2, "PhysFlat": 2}, "ring": {"FirePct": 2, "FireFlat": 2, "PhysFlat": 2}, "amulet": {"TrapLvl": 5, "EsGlobal": 2}})),
  dict(name="Acolyte of Chayula", share=11.1, defence=["dex", "int"], weapons=["warstaff"], core=PHYS_CORE,
       slots=life(["dex", "int"], "Dex", chaos=3, extra={
         "weapon": {**PHYS_W, "MeleeLvl": 3, "Leech": 1},
         "gloves": {"AtkSpeed": 3, "PhysFlat": 2, "Leech": 2}, "ring": {"PhysFlat": 2, "ChaosPct": 2, "Leech": 1},
         "amulet": {"MeleeLvl": 5, "EsGlobal": 2}})),
  dict(name="Deadeye", share=7.3, defence=["dex"], weapons=["bow"], core=PHYS_CORE + ["LightFlat", "EleAtk"],
       slots=life(["dex"], "Dex", extra={
         "weapon": {**PHYS_W, "CritDmg": 2, "LightFlat": 3, "ColdFlat": 1, "FireFlat": 1, "EleAtk": 2, "ProjLvl": 4, "Arrow": 3},
         "quiver": {"AtkSpeed": 3, "BowDmg": 3, "ProjLvl": 4, "PhysFlat": 2, "Crit": 2, "CritDmg": 2, "Pierce": 1},
         "gloves": {"AtkSpeed": 3, "LightFlat": 3, "PhysFlat": 2, "CritDmg": 1},
         "ring": {"LightFlat": 2, "PhysFlat": 2, "LightPct": 2}, "amulet": {"ProjLvl": 5, "CritDmg": 2, "Crit": 1}})),
  dict(name="Infernalist", share=7.0, defence=["int"], weapons=["staff"], core=["SpellLvl", "FireLvl", "MoreSpell", "MoreSpellHybrid", "SpellDmg", "FirePct", "GainFire"],
       slots=life(["int"], "Int", body_spirit=3, extra={
         "weapon": {"SpellLvl": 5, "FireLvl": 5, "MoreSpell": 4, "MoreSpellHybrid": 3, "SpellDmg": 3, "FirePct": 3, "GainFire": 3, "Cast": 3, "SpellCrit": 1, "Mana": 2, "ManaRegen": 2},
         "armour": {"Mana": 2}, "jewel": {"EsGlobal": 2, "Mana": 2, "ManaRegen": 2, "Cast": 2},
         "ring": {"FirePct": 2}, "amulet": {"SpellLvl": 5, "SpellCrit": 1}})),
  dict(name="Assassin", share=6.0, defence=["dex", "int"], weapons=["dagger"], core=PHYS_CORE + ["Ailment"],
       slots=life(["dex", "int"], "Dex", body_spirit=3, extra={
         "weapon": {**PHYS_W, "MeleeLvl": 3, "Ailment": 3},
         "gloves": {"AtkSpeed": 3, "PhysFlat": 2}, "ring": {"PhysFlat": 2, "ChaosPct": 2}, "amulet": {"MeleeLvl": 5, "EsGlobal": 2}})),
  dict(name="Gemling Legionnaire", share=3.9, defence=["str", "dex"], weapons=["crossbow"], core=PHYS_CORE + ["FireFlat", "EleAtk"],
       slots=life(["str", "dex"], "AnyAttr", extra={
         "weapon": {"PhysPct": 4, "PhysHybrid": 3, "PhysFlat": 3, "FireFlat": 3, "ColdFlat": 1, "LightFlat": 1, "EleAtk": 3, "Crit": 1, "CritDmg": 2, "AtkSpeed": 1, "Ammo": 1},
         "gloves": {"FireFlat": 2, "PhysFlat": 2}, "ring": {"FireFlat": 2, "PhysFlat": 2, "FirePct": 2}, "amulet": {"ProjLvl": 5, "CritDmg": 1}})),
  dict(name="Knight", share=3.6, defence=["str"], weapons=["sword+one_hand_weapon"], core=PHYS_CORE + ["LightFlat", "EleAtk"],
       slots=life(["str"], "Str", extra={
         "weapon": {**PHYS_W, "LightFlat": 3, "EleAtk": 2, "MeleeLvl": 3},
         "targe": {"Life": 3, "LifeHybrid": 2, "DefPct": 2, "DefFlat": 1, "Res": 2, "Chaos": 2, "Block": 3, "MaxRes": 3, "Str": 1},
         "gloves": {"AtkSpeed": 3, "LightFlat": 3, "PhysFlat": 2}, "ring": {"LightFlat": 3, "PhysFlat": 2}, "amulet": {"MeleeLvl": 5}})),
  # Everyone else (~30% of the ladder): broad profiles with a higher bar, so other weapons still get a verdict.
  dict(name="", share=0, defence=["str", "dex", "int"],
       weapons=["mace", "axe", "spear", "claw", "flail", "talisman", "sword", "dagger", "bow", "crossbow", "warstaff"], core=PHYS_CORE + ["EleAtk"],
       slots=life(["str", "dex", "int"], "AnyAttr", extra={
         "weapon": {**PHYS_W, **ELE_W, "MeleeLvl": 3, "ProjLvl": 3},
         "shield": {"Life": 3, "LifeHybrid": 2, "DefPct": 2, "DefFlat": 1, "Res": 2, "Chaos": 2, "Block": 2, "MaxRes": 3, "AnyAttr": 1},
         "gloves": {"AtkSpeed": 2, "CritDmg": 1}, "amulet": {"CritDmg": 1}})),
  dict(name="", share=0, defence=["int"], weapons=["wand", "staff"], core=["SpellLvl", "ElemLvl", "MoreSpell", "MoreSpellHybrid", "SpellDmg", "GainAny"],
       slots=life(["int"], "Int", extra={
         "weapon": {"SpellLvl": 5, "ElemLvl": 4, "MoreSpell": 4, "MoreSpellHybrid": 3, "SpellDmg": 3, "GainAny": 3, "Cast": 3, "SpellCrit": 2, "Mana": 1, "ManaRegen": 1},
         "focus": {"SpellLvl": 5, "MoreSpell": 4, "SpellDmg": 3, "DefPct": 2, "DefFlat": 1, "Cast": 2, "SpellCrit": 2, "Mana": 1},
         "jewel": {"Cast": 2, "EsGlobal": 2, "Mana": 1}, "amulet": {"SpellLvl": 5, "SpellCrit": 2}})),
  dict(name="", share=0, defence=["int"], weapons=["sceptre"], core=["SpiritPct", "MinionLvl", "AllyDmg"],
       slots={"weapon": {"SpiritPct": 4, "SpiritMana": 3, "MinionLvl": 5, "AllyDmg": 3, "AllySpeed": 3, "AllyCrit": 2, "MinionLife": 1, "Mana": 1},
              "amulet": {"MinionLvl": 5, "Life": 3, "EsGlobal": 2, "Res": 2, "Chaos": 2, "Int": 1}}),
]

# Mods that multiply each other: (slot, [group(s) per part], bonus for 2 parts, bonus for all parts).
# A part counts at T3 or better; the bonus is scaled by the parts' average tier factor.
ARMOUR_COMBOS = [
    ("boots", [["Move"], ["Life", "LifeHybrid"], ["Res", "Chaos"]], 0.5, 1.5),
    ("body_armour", [["Spirit"], ["Life", "LifeHybrid"], ["DefPct"]], 0.5, 1.5),
]
def attack(weapon_parts, flat, level=None):
    c = [("weapon", weapon_parts, 1.0, 2.5), ("gloves", [["AtkSpeed"], flat, ["Life"]], 0.5, 1.5),
         ("ring", [flat, ["Life"], ["Res", "Chaos"]], 0.5, 1.0)]
    if level: c.append(("amulet", [[level], ["CritDmg", "EsGlobal"], ["Life", "LifePct"]], 0.5, 1.5))
    return c
PHYS_PARTS = [["PhysPct"], ["PhysFlat", "PhysHybrid"], ["AtkSpeed"]]
CASTER = lambda lvls: [("weapon", [lvls, ["MoreSpell", "SpellDmg", "FirePct"], ["Cast"]], 1.0, 2.5),
                       ("amulet", [["SpellLvl"], ["EsGlobal", "SpellCrit"], ["Life", "LifePct"]], 0.5, 1.5)]
COMBOS = {
    "Master at Arms": attack(PHYS_PARTS, ["PhysFlat"], "MeleeLvl"),
    "Infiltrator": attack([["TrapLvl"], ["PhysFlat", "FireFlat", "EleAtk"], ["PhysPct", "TrapMods"]], ["FireFlat", "PhysFlat"], "TrapLvl"),
    "Acolyte of Chayula": attack(PHYS_PARTS, ["PhysFlat"], "MeleeLvl"),
    "Deadeye": attack(PHYS_PARTS, ["LightFlat", "PhysFlat"], "ProjLvl")
               + [("weapon", [["LightFlat"], ["EleAtk"], ["AtkSpeed"]], 1.0, 2.5), ("quiver", [["BowDmg"], ["AtkSpeed"], ["ProjLvl", "CritDmg"]], 1.0, 2.5)],
    "Infernalist": CASTER(["SpellLvl", "FireLvl"]),
    "Assassin": attack(PHYS_PARTS, ["PhysFlat"], "MeleeLvl"),
    "Gemling Legionnaire": attack([["PhysPct"], ["PhysFlat", "PhysHybrid"], ["FireFlat", "EleAtk"]], ["FireFlat", "PhysFlat"], "ProjLvl"),
    "Knight": attack(PHYS_PARTS, ["LightFlat", "PhysFlat"], "MeleeLvl") + [("targe", [["Block"], ["Life"], ["MaxRes", "Res"]], 0.5, 1.5)],
}
def combos(b):
    if b["name"]: return ARMOUR_COMBOS + COMBOS[b["name"]]
    if "sceptre" in b["weapons"]: return [("weapon", [["SpiritPct"], ["MinionLvl"], ["AllyDmg", "AllySpeed"]], 1.0, 2.5)]
    return ARMOUR_COMBOS + (CASTER(["SpellLvl", "ElemLvl"]) if "wand" in b["weapons"] else [("weapon", PHYS_PARTS, 1.0, 2.5)])

# The guide facts (weapons|defences|damage|stats) each tuned profile was written from. When a dashboard update finds
# the same facts it keeps the tuned weights; changed or new guides get weights from rules (RareItemScorer.FromGuide).
GUIDE_KEYS = {
    "Master at Arms": "Two Hand Swords|Life,Armour,Evasion,Leech|Physical,Lightning|Maximum Life,Elemental Resistances (to cap),Armour,Evasion,Attack Speed,Physical Damage,Life Leech,Area of Effect",
    "Infiltrator": "Traps|Life,Evasion,Energy Shield|Fire,Chaos,Physical|Maximum Life,Elemental Resistances (to cap),Evasion,Energy Shield,Elemental Damage,Ignite / Flammability Magnitude,Cooldown Recovery Rate,Spirit",
    "Acolyte of Chayula": "Quarterstaves|Life,Evasion,Energy Shield,Leech|Chaos,Physical|Maximum Life,Evasion,Energy Shield,Attack Speed,Physical Damage,Chaos Resistance,Elemental Resistances (to cap),Life Leech",
    "Deadeye": "Bows,Quivers|Life,Evasion|Lightning|Maximum Life,Elemental Resistances (to cap),Evasion,+ Level of Projectile Skills,Attack Speed,Added flat damage,Elemental Damage,Movement Speed",
    "Infernalist": "Staves|Life,Energy Shield|Fire|+ Level of Spell Skills,Energy Shield,Maximum Life,Elemental Resistances (to cap),Mana Regeneration,Cast Speed,Spell Damage,Spirit",
    "Assassin": "Daggers|Life,Evasion,Energy Shield|Chaos,Physical|Maximum Life,Elemental Resistances (to cap),Evasion,Chaos Resistance,Chance to Poison,Attack Speed,Added flat damage,Spirit",
    "Gemling Legionnaire": "Crossbows|Life,Armour,Evasion|Fire,Chaos|Maximum Life,Armour,Evasion,Elemental Resistances (to cap),Elemental Damage,Cooldown Recovery Rate,Area of Effect,+ Level of Projectile Skills",
    "Knight": "One Hand Swords,Targes|Life,Armour,Block|Lightning,Physical|Maximum Life,Elemental Resistances (to cap),Armour,Block Chance,Attack Speed,Added flat damage,Elemental Damage,Chance to Shock",
}

out = []
for b in BUILDS:
    slots = {}
    for slot, wants in b["slots"].items():
        m = {}
        for g, w in wants.items():
            for t in expand(g): m[t] = max(m.get(t, 0), w)
        slots[slot] = dict(sorted(m.items()))
    out.append(dict(name=b["name"], share=b["share"], guide=GUIDE_KEYS.get(b["name"], ""), defence=b["defence"], weapons=b["weapons"],
                    core=sorted(set().union(*(expand(g) for g in b["core"]))), slots=slots,
                    combos=[dict(slot=s, parts=[sorted(set().union(*(expand(g) for g in part))) for part in parts], two=two, all=full)
                            for s, parts, two, full in combos(b)]))
json.dump(dict(league="Conquerors of Wraeclast", date="2026-12-14", builds=out,
               groups={g: sorted(expand(g)) for g in GROUPS}),
          open(sys.argv[2], "w", encoding="utf-8", newline="\n"), separators=(",", ":"))
used = sorted({t for b in out for s in b["slots"].values() for t in s})
print(len(out), "profiles,", len(used), "mod types"); print("\n".join(used))
