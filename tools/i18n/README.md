# zh-TW (Traditional Chinese) localization

Two independent layers:

| What | Where | Source |
|---|---|---|
| UI strings (dashboard, overlay HUD, tray) | `src/POE2Radar.Overlay/Localization/zh-TW.json` | hand-translated; game terms follow the official zh-TW client wording |
| Game names (entities, areas, curated landmarks) + zh→en matching tables | `src/POE2Radar.Core/Game/i18n/zh-TW/*.json` | **generated** from the official client data by `regenerate_zh_tw.py` |
| Atlas map / content names | `translates` blocks already in `Game/atlas_maps.json`, `Game/atlas_content.json` (+ `areas.json` above) | official client data |

The language is `RadarSettings.Language` (`"en"` / `"zh-TW"`), switchable in the dashboard
(Settings → Radar Display → Language). It only changes what is *displayed*. Matching is
client-language independent: zh-TW item names, atlas map/content names and the ritual-shop UI text
read from a Traditional-Chinese client are mapped back to English internally, whatever the display
language is.

## Regenerating after a patch

Needs Python 3 and Node.js (`npx`). From the repo root:

```
python tools/i18n/regenerate_zh_tw.py
```

It asks the PoE2 patch server for the live CDN version, exports the needed `.datc64` tables in
English + Traditional Chinese with `pathofexile-dat`, and rewrites `src/POE2Radar.Core/Game/i18n/zh-TW/`.
It prints entity names with no official zh-TW text (they stay English) and curated-landmark labels it
could not translate — add those to `landmarks_manual.zh-TW.json` (community labels such as
"Boss - Shark" or "(+2 Passive)" have no in-game text) and run it again.
