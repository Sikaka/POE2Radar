namespace POE2Radar.Overlay.Web;

/// <summary>
/// Self-contained web dashboard served at <c>GET /</c> by <see cref="ApiServer"/>. One inlined
/// HTML/CSS/JS document — no external assets beyond Google Fonts. The Console tab reads/writes
/// radar/visual settings via <c>/api/settings</c> (the only writes it makes — flags + calibration,
/// never flask/automation); the Filters tab manages watched/hidden lists via <c>/api/watched</c> /
/// <c>/api/hidden</c>; the Dashboard tab polls the same-origin read endpoints (<c>/state</c>,
/// <c>/entities</c>, <c>/landmarks</c>, <c>/api/nav</c>).
/// </summary>
internal static class DashboardHtml
{
    public const string Page = """
<!DOCTYPE html>
<html lang="en">
<head>
<meta charset="utf-8" />
<meta name="viewport" content="width=device-width, initial-scale=1" />
<title>POE2Radar 繁中增強版</title>
<!-- Self-contained: no external fonts/CDNs. Falls back to local system serif/mono fonts. -->
<style>
  :root{
    --bg:#0a0907; --bg2:#100d09; --panel:#15110b; --panel2:#1b1610;
    --line:#3a2f1d; --line-soft:#271f14;
    --ink:#e8dcc2; --ink-dim:#9c8e72; --ink-faint:#6b5f49;
    --gold:#c8a049; --gold-bright:#ecca7e; --gold-deep:#8a6d34;
    --blood:#9c342a; --blood-bright:#d6584a;
    --rare:#f1e36b; --magic:#7f93ff; --unique:#d2641e; --normal:#cdc6b4;
    --good:#79b06a; --poi:#4bb3c4;
    --shadow:0 18px 40px -20px rgba(0,0,0,.9);
  }
  *{box-sizing:border-box}
  html,body{height:100%}
  body{
    margin:0; background:
      radial-gradient(120% 90% at 50% -10%, #1a150d 0%, var(--bg) 55%) fixed,
      var(--bg);
    color:var(--ink);
    font-family:"IBM Plex Mono","Consolas",ui-monospace,monospace;
    font-size:13px; line-height:1.5;
    -webkit-font-smoothing:antialiased;
    overflow:hidden;
  }
  /* grain + vignette atmosphere */
  body::before{
    content:""; position:fixed; inset:0; pointer-events:none; z-index:999;
    background:radial-gradient(120% 120% at 50% 40%, transparent 58%, rgba(0,0,0,.55) 100%);
    mix-blend-mode:multiply;
  }
  body::after{
    content:""; position:fixed; inset:0; pointer-events:none; z-index:998; opacity:.045;
    background-image:url("data:image/svg+xml,%3Csvg xmlns='http://www.w3.org/2000/svg' width='160' height='160'%3E%3Cfilter id='n'%3E%3CfeTurbulence type='fractalNoise' baseFrequency='.9' numOctaves='2'/%3E%3C/filter%3E%3Crect width='100%25' height='100%25' filter='url(%23n)'/%3E%3C/svg%3E");
  }

  .shell{display:grid; grid-template-rows:auto 1fr; height:100vh}

  /* ── masthead ── */
  header{
    display:flex; align-items:center; gap:20px; padding:14px 26px;
    border-bottom:1px solid var(--line);
    background:linear-gradient(180deg, rgba(30,24,14,.6), transparent);
  }
  .mark{display:flex; align-items:baseline; gap:12px}
  .mark h1{
    font-family:"Cinzel","Georgia",serif; font-weight:700; font-size:22px; margin:0;
    letter-spacing:.14em; color:var(--gold-bright);
    text-shadow:0 1px 0 #000, 0 0 22px rgba(200,160,73,.25);
  }
  .mark .sub{font-size:10px; letter-spacing:.42em; color:var(--ink-faint); text-transform:uppercase}
  .hgap{flex:1}
  .conn{display:flex; align-items:center; gap:9px; font-size:11px; letter-spacing:.1em; color:var(--ink-dim); text-transform:uppercase}
  .dot{width:9px; height:9px; border-radius:50%; background:var(--blood); box-shadow:0 0 0 0 rgba(214,88,74,.5); }
  .conn.live .dot{background:var(--good); animation:pulse 2.2s infinite}
  @keyframes pulse{0%{box-shadow:0 0 0 0 rgba(121,176,106,.5)}70%{box-shadow:0 0 0 7px rgba(121,176,106,0)}100%{box-shadow:0 0 0 0 rgba(121,176,106,0)}}
  .area-chip{
    font-family:"Cinzel","Georgia",serif; letter-spacing:.08em; color:var(--ink);
    border:1px solid var(--line); padding:5px 14px; border-radius:2px;
    background:var(--panel); font-size:13px;
  }
  .area-chip b{color:var(--gold-bright); font-weight:600}

  /* ── body grid ── */
  .body{display:grid; grid-template-columns:300px 1fr; gap:0; min-height:0}
  aside{
    border-right:1px solid var(--line); padding:22px 22px 0;
    overflow-y:auto; background:linear-gradient(180deg, rgba(20,16,10,.5), transparent 220px);
  }
  main{display:grid; grid-template-rows:auto 1fr; min-height:0; min-width:0}

  /* ── vitals ── */
  .vital{margin-bottom:18px}
  .vital .vlabel{display:flex; justify-content:space-between; font-size:10px; letter-spacing:.18em; text-transform:uppercase; color:var(--ink-dim); margin-bottom:6px}
  .vital .vlabel .num{color:var(--ink); font-weight:600}
  .bar{height:9px; border:1px solid var(--line); background:#0c0a07; border-radius:1px; overflow:hidden; position:relative}
  .bar > i{display:block; height:100%; transition:width .35s ease}
  .bar.hp > i{background:linear-gradient(90deg,#6e1f18,var(--blood-bright))}
  .bar.es > i{background:linear-gradient(90deg,#1f6e63,#33e0c4)}
  .bar.mana > i{background:linear-gradient(90deg,#23306e,var(--magic))}

  .sect{font-family:"Cinzel","Georgia",serif; font-size:12px; letter-spacing:.22em; text-transform:uppercase; color:var(--gold); margin:24px 0 12px; display:flex; align-items:center; gap:10px}
  .sect::after{content:""; flex:1; height:1px; background:linear-gradient(90deg,var(--line),transparent)}

  .kv{display:flex; justify-content:space-between; padding:5px 0; border-bottom:1px dotted var(--line-soft); font-size:12px}
  .kv span:first-child{color:var(--ink-faint); letter-spacing:.04em}
  .kv span:last-child{color:var(--ink); font-weight:500}

  .tally{display:grid; grid-template-columns:1fr 1fr; gap:7px; margin-top:4px}
  .tally .t{border:1px solid var(--line-soft); background:var(--panel); padding:9px 10px; border-radius:2px}
  .tally .t .n{font-size:20px; font-weight:600; color:var(--gold-bright); font-family:"Cinzel","Georgia",serif; line-height:1}
  .tally .t .l{font-size:9px; letter-spacing:.16em; text-transform:uppercase; color:var(--ink-faint); margin-top:4px}

  /* ── zone leveling notes ── */
  .znotes{margin-top:12px; padding:11px 13px; border:1px solid var(--line-soft); border-left:2px solid var(--gold-deep); border-radius:2px; background:var(--panel); white-space:pre-wrap; font-size:11px; line-height:1.5; color:var(--ink-dim); max-height:240px; overflow:auto}
  .znotes .zt{font-family:"Cinzel","Georgia",serif; font-size:11px; letter-spacing:.1em; color:var(--gold-bright); margin-bottom:6px; white-space:normal}

  /* ── tabs ── */
  .tabs{display:flex; gap:2px; padding:14px 26px 0; border-bottom:1px solid var(--line)}
  .tab{
    font-family:"Cinzel","Georgia",serif; font-size:12px; letter-spacing:.16em; text-transform:uppercase;
    color:var(--ink-faint); background:transparent; border:1px solid transparent; border-bottom:none;
    padding:9px 20px; cursor:pointer; border-radius:3px 3px 0 0; position:relative; top:1px;
  }
  .tab:hover{color:var(--ink-dim)}
  .tab.on{color:var(--gold-bright); background:var(--panel); border-color:var(--line); }
  .tab.on::after{content:""; position:absolute; left:0; right:0; bottom:-1px; height:2px; background:var(--panel)}

  .view{overflow:auto; padding:22px 26px; min-height:0}
  .view[hidden]{display:none}
  /* ── atlas tab ── */
  .arow{display:grid; grid-template-columns:minmax(200px,2fr) minmax(120px,1.4fr) 120px; gap:10px; align-items:center;
        padding:5px 10px; border-bottom:1px solid var(--line); font-size:13px}
  .arow.ahead{font-weight:600; color:var(--ink-dim); border-bottom:1px solid var(--line); position:sticky; top:0; background:var(--panel)}
  .arow.val{background:rgba(255,168,38,.07)}
  .arow .acode{font-family:ui-monospace,Consolas,monospace; color:var(--ink)}
  .arow.val .acode{color:var(--gold-bright)}
  .arow .aname{color:var(--ink-dim)}
  .arow .aid{display:inline-block; min-width:22px; color:var(--ink-dim); font-family:ui-monospace,Consolas,monospace}
  .rin{color:#6ee787; font-weight:600} .rno{color:var(--ink-dim); opacity:.5}
  .arow.nrow{grid-template-columns:60px minmax(90px,1fr) minmax(200px,2fr) 130px; cursor:pointer}
  .arow.nrow:hover{background:rgba(255,255,255,.04)}
  .arow.nrow.sel{background:rgba(60,220,255,.16); outline:1px solid var(--edge,#3cdcff)}
  .amono{font-family:ui-monospace,Consolas,monospace; color:var(--ink-dim); font-size:12px}
  .ntag{font-size:10px; font-weight:600; padding:0 6px; border-radius:8px; border:1px solid var(--line); margin-right:3px}
  .ntag.tc{color:#ff9f43;border-color:#a35a00} .ntag.tv{color:var(--ink-dim)} .ntag.tu{color:#6ee787;border-color:#2f6b3f}
  .ntag.tk{color:#73a6ff;border-color:#2a4a80} .ntag.ts{color:#c98bff;border-color:#5a3a80}
  .akind{font-size:11px; font-weight:600; padding:1px 8px; border-radius:10px; border:1px solid var(--line); color:var(--ink-dim)}
  .akind.k-boss{color:#ff7300; border-color:#ff7300} .akind.k-unique{color:#ff9f43; border-color:#a35a00}
  .akind.k-tower{color:#73a6ff; border-color:#2a4a80} .akind.k-merchant{color:#c98bff; border-color:#5a3a80}

  /* ── controls ── */
  .controls{display:flex; flex-wrap:wrap; gap:8px; align-items:center; margin-bottom:16px}
  .chip{
    font-size:11px; letter-spacing:.06em; color:var(--ink-dim);
    border:1px solid var(--line-soft); background:var(--panel); padding:6px 12px; border-radius:14px; cursor:pointer;
    transition:all .15s;
  }
  .chip:hover{border-color:var(--gold-deep); color:var(--ink)}
  .chip.on{background:var(--gold-deep); border-color:var(--gold); color:#1a140a; font-weight:600}
  .chips{display:flex; flex-wrap:wrap; gap:6px; margin:4px 0 12px}
  #shEmpty[hidden],#shBody[hidden]{display:none}
  .shRange{display:flex; gap:6px; margin:6px 0 12px}
  .shRange button{font-family:inherit; font-size:11px; color:var(--ink-dim); background:transparent; border:1px solid var(--line); border-radius:3px; padding:5px 12px; cursor:pointer}
  .shRange button.on{color:var(--gold-bright); border-color:var(--gold-deep); background:var(--panel2)}
  .shHero{display:flex; align-items:baseline; gap:14px; flex-wrap:wrap; margin:4px 0 10px}
  .shHero .big{font-size:24px; color:var(--gold-bright)}
  .shHero .sub{font-size:12px; color:var(--ink-dim)}
  .shWrap{position:relative}
  .shWrap svg{display:block; width:100%; height:240px}
  .shTip{position:absolute; pointer-events:none; background:var(--bg2); border:1px solid var(--line); border-radius:3px; padding:8px 10px; font-size:11px; color:var(--ink); white-space:nowrap; display:none; z-index:2}
  .shTip .tt{color:var(--ink-dim); margin-bottom:4px}
  .shTip .tv{color:var(--gold-bright); font-size:13px; margin-bottom:4px}
  .view[data-view=maps] [hidden]{display:none}
  #mpRel th,#mpRel td:not(:first-child){white-space:nowrap}
  .mpKpis{display:flex; flex-wrap:wrap; gap:10px 28px; margin:6px 0 10px}
  .mpKpi .v{font-size:20px; color:var(--gold-bright)}
  .mpKpi .l{font-size:11px; color:var(--ink-dim); margin-top:2px}
  .mpCols{display:grid; grid-template-columns:repeat(auto-fit,minmax(280px,1fr)); gap:6px 28px; padding:8px 0}
  .mpMod{font-size:12px; color:var(--ink-dim); padding:2px 0}
  .mpRun{border-bottom:1px dotted var(--line-soft)}
  .mpRun summary{cursor:pointer; display:flex; flex-wrap:wrap; gap:4px 16px; padding:7px 0; font-size:12px; color:var(--ink)}
  .mpRun summary .dim{color:var(--ink-dim)}
  .mpRun summary .nm{flex:1; min-width:140px}
  .mpRun summary .val{color:var(--gold-bright); min-width:80px; text-align:right}
  .shTable{width:100%; border-collapse:collapse; font-size:12px; margin-top:6px}
  .shTable th{color:var(--ink-faint); font-weight:400; text-align:right; padding:4px 6px; border-bottom:1px solid var(--line-soft)}
  .shTable th:first-child,.shTable td:first-child{text-align:left}
  .shTable td{text-align:right; padding:4px 6px; border-bottom:1px dotted var(--line-soft); color:var(--ink)}
  .shTable td.dim{color:var(--ink-dim)}
  input[type=search]{
    font-family:inherit; font-size:12px; color:var(--ink); background:#0c0a07;
    border:1px solid var(--line); border-radius:2px; padding:7px 12px; min-width:200px; flex:1;
  }
  input[type=search]:focus{outline:none; border-color:var(--gold-deep)}
  input[type=search]::placeholder{color:var(--ink-faint)}

  /* ── tables ── */
  table{width:100%; border-collapse:collapse; font-size:12px}
  thead th{
    text-align:left; font-weight:500; font-size:10px; letter-spacing:.14em; text-transform:uppercase;
    color:var(--ink-faint); padding:8px 10px; border-bottom:1px solid var(--line); position:sticky; top:-22px;
    background:var(--bg);
  }
  tbody td{padding:7px 10px; border-bottom:1px solid var(--line-soft); white-space:nowrap}
  tbody tr:hover{background:rgba(200,160,73,.05)}
  .meta{color:var(--ink-faint); font-size:11px; max-width:380px; overflow:hidden; text-overflow:ellipsis}
  .rar-Normal{color:var(--normal)} .rar-Magic{color:var(--magic)} .rar-Rare{color:var(--rare)} .rar-Unique{color:var(--unique)}
  .pill{font-size:9px; letter-spacing:.1em; text-transform:uppercase; padding:2px 7px; border-radius:10px; border:1px solid currentColor}
  .friendly{color:var(--good)} .hostile{color:var(--blood-bright)}
  .num-r{text-align:right; color:var(--ink-dim)}
  .hpbar{width:60px; height:6px; border:1px solid var(--line); border-radius:1px; overflow:hidden; display:inline-block; vertical-align:middle}
  .hpbar > i{display:block; height:100%; background:linear-gradient(90deg,#6e1f18,var(--blood-bright))}

  .lm{display:flex; align-items:center; gap:14px; padding:11px 14px; border:1px solid var(--line-soft); border-radius:3px; margin-bottom:8px; background:var(--panel)}
  .lm:hover{border-color:var(--gold-deep)}
  .lm .name{font-family:"Spectral","Georgia",serif; font-size:15px; color:var(--gold-bright); font-style:italic}
  .lm .path{font-size:10px; color:var(--ink-faint); overflow:hidden; text-overflow:ellipsis; white-space:nowrap}
  .lm .dist{margin-left:auto; font-family:"Cinzel","Georgia",serif; color:var(--ink); font-size:14px; flex:none}
  .lm .dist small{color:var(--ink-faint); font-size:9px; letter-spacing:.1em; display:block; text-align:right}

  .empty{color:var(--ink-faint); text-align:center; padding:60px 0; font-style:italic; font-family:"Spectral","Georgia",serif; font-size:15px}
  ::-webkit-scrollbar{width:10px;height:10px}
  ::-webkit-scrollbar-thumb{background:var(--line); border-radius:5px; border:2px solid var(--bg)}
  ::-webkit-scrollbar-track{background:transparent}

  /* ── console / control panel ── */
  .panel-grid{display:grid; grid-template-columns:repeat(auto-fill,minmax(330px,1fr)); gap:22px; align-items:start}
  .card{border:1px solid var(--line); border-radius:4px; background:var(--panel); padding:18px 22px; box-shadow:var(--shadow)}
  .card h3{font-family:"Cinzel","Georgia",serif; font-size:12px; letter-spacing:.2em; text-transform:uppercase; color:var(--gold); margin:0 0 8px}
  .card h3 .tag{color:var(--ink-faint); font-size:10px; letter-spacing:.1em}
  .row{display:flex; align-items:center; justify-content:space-between; gap:16px; padding:11px 0; border-bottom:1px dotted var(--line-soft)}
  .row:last-child{border-bottom:none}
  .row .rl{font-size:12px; color:var(--ink); min-width:0}
  .row .rl small{display:block; color:var(--ink-faint); font-size:10px; letter-spacing:.03em; margin-top:3px; line-height:1.4}
  .sw{position:relative; width:44px; height:23px; flex:none; cursor:pointer; display:inline-block}
  .sw input{opacity:0; width:0; height:0; position:absolute}
  .sw .track{position:absolute; inset:0; background:#0c0a07; border:1px solid var(--line); border-radius:12px; transition:.2s}
  .sw .knob{position:absolute; top:3px; left:3px; width:15px; height:15px; border-radius:50%; background:var(--ink-faint); transition:.2s}
  .sw input:checked ~ .track{background:var(--gold-deep); border-color:var(--gold)}
  .sw input:checked ~ .knob{transform:translateX(21px); background:var(--gold-bright); box-shadow:0 0 9px -1px var(--gold-bright)}
  .numin{font-family:inherit; font-size:12px; color:var(--ink); background:#0c0a07; border:1px solid var(--line); border-radius:2px; padding:6px 9px; width:96px; text-align:right}
  .numin:focus{outline:none; border-color:var(--gold-deep)}
  .ro{color:var(--gold-bright); font-family:"Cinzel","Georgia",serif; font-size:14px}
  .hint-row{color:var(--ink-faint)!important; font-size:11px!important; font-style:italic}
  .saved{font-size:10px; letter-spacing:.18em; text-transform:uppercase; color:var(--good); opacity:0; transition:opacity .3s}
  .saved.show{opacity:1}

  /* ── icon / mechanic style editors ── */
  .stylerow{display:flex; align-items:center; gap:9px; padding:9px 0; border-bottom:1px dotted var(--line-soft); flex-wrap:wrap}
  .stylerow:last-child{border-bottom:none}
  .stylerow .nm{flex:1 1 110px; min-width:90px; font-size:12px; color:var(--ink)}
  .stylerow .sw{width:38px; height:20px}
  .stylerow .sw .knob{width:13px; height:13px}
  .stylerow .sw input:checked ~ .knob{transform:translateX(18px)}
  input[type=color]{width:30px; height:24px; padding:0; border:1px solid var(--line); background:#0c0a07; border-radius:2px; cursor:pointer; flex:none}
  input[type=range].op{width:78px; accent-color:var(--gold); flex:none}
  .opv{font-size:10px; color:var(--ink-faint); width:30px; text-align:right}
  .numin.sz{width:56px}
  .mechrow{border:1px solid var(--line-soft); border-radius:3px; background:var(--panel2); padding:10px 12px; margin-bottom:8px}
  .mechrow .top{display:flex; align-items:center; gap:9px; margin-bottom:8px}
  .modgroups{display:flex; flex-wrap:wrap; align-items:center; gap:5px; margin:6px 0}
  .modgroup{display:inline-flex; flex-wrap:wrap; align-items:center; gap:4px; border:1px solid var(--line); border-radius:4px; padding:4px; cursor:pointer}
  .modgroup.active{border-color:var(--gold); background:var(--panel)}
  .modterm{display:inline-flex; gap:4px; align-items:center; padding:2px 5px; border-radius:4px; background:rgba(200,160,73,.14)}
  .modterm button{border:0; background:none; color:var(--ink-dim); cursor:pointer; padding:0 2px}
  .modedit{display:flex; gap:5px; align-items:center; margin-bottom:8px}
  .modedit input{flex:1; min-width:0; margin:0}
  .mechrow .top input.mname{flex:1; font-family:inherit; font-size:12px; color:var(--ink); background:#0c0a07; border:1px solid var(--line); border-radius:2px; padding:5px 9px}
  .mechrow .matchin{width:100%; font-family:inherit; font-size:11px; color:var(--ink-dim); background:#0c0a07; border:1px solid var(--line); border-radius:2px; padding:5px 9px; margin-bottom:8px}
  .mechrow .ctl{display:flex; align-items:center; gap:9px; flex-wrap:wrap}
  .mcats{display:flex; align-items:center; gap:6px; flex-wrap:wrap; margin-bottom:8px}
  .mcats-lbl{font-size:10px; letter-spacing:.06em; text-transform:uppercase; color:var(--ink-faint); margin-right:2px}
  .mcats-hint{font-size:10px; font-style:italic; color:var(--ink-faint)}
  .catchip{display:inline-flex; align-items:center; font-size:11px; color:var(--ink-dim); background:#0c0a07; border:1px solid var(--line); border-radius:10px; padding:2px 9px; cursor:pointer; user-select:none}
  .catchip:hover{border-color:var(--gold-deep)}
  .catchip.on{color:var(--bg); background:var(--gold); border-color:var(--gold-bright); font-weight:600}
  .catchip input{display:none}
  /* Display-rule rows: collapsed one-line header, expand to the full editor. */
  .drrow{padding:8px 12px}
  .drhead{display:flex; align-items:center; gap:9px; cursor:pointer}
  .drhead .sw{flex:none}
  .drcaret{color:var(--ink-faint); width:10px; font-size:10px; flex:none}
  .drswatch{width:15px; height:15px; flex:none; display:inline-flex}
  .drswatch svg{width:15px; height:15px; display:block}
  .drnm{font-weight:600; color:var(--ink); white-space:nowrap; flex:none; max-width:200px; overflow:hidden; text-overflow:ellipsis}
  .drsum{flex:1 1 auto; min-width:0; color:var(--ink-faint); font-size:11px; white-space:nowrap; overflow:hidden; text-overflow:ellipsis}
  .drbadges{display:inline-flex; gap:4px; flex:none}
  .drbadge{font-size:9px; text-transform:uppercase; letter-spacing:.05em; color:var(--ink-dim); border:1px solid var(--line); border-radius:8px; padding:1px 6px; white-space:nowrap}
  .drbadge.hide{color:var(--blood-bright); border-color:var(--blood)}
  .drrow.off .drnm,.drrow.off .drsum,.drrow.off .drswatch{opacity:.45}
  .drbody{margin-top:10px; padding-top:10px; border-top:1px dotted var(--line-soft)}
  .drbody .top{align-items:center; margin-bottom:8px}
  .drord{display:inline-flex; gap:2px; flex:none}
  .drhead .delbtn{flex:none}
  .ordbtn{font-size:10px; line-height:1; color:var(--ink-dim); background:#0c0a07; border:1px solid var(--line); border-radius:2px; padding:3px 6px; cursor:pointer}
  .ordbtn:hover{color:var(--gold-bright); border-color:var(--gold-deep)}
  .drconds{display:flex; align-items:center; gap:10px; flex-wrap:wrap; margin-bottom:8px}
  .drsel{display:inline-flex; align-items:center; gap:5px; font-size:10px; letter-spacing:.05em; text-transform:uppercase; color:var(--ink-faint)}
  .drsel select{font-family:inherit; font-size:11px; text-transform:none; letter-spacing:0; color:var(--ink); background:#0c0a07; border:1px solid var(--line); border-radius:2px; padding:3px 6px}
  .drsel select:hover{border-color:var(--gold-deep)}
  .drflag{display:inline-flex; align-items:center; gap:5px; font-size:11px; color:var(--ink-dim); cursor:pointer; user-select:none; white-space:nowrap}
  .dr-hideflag{color:var(--blood-bright)}
  .drrow.hideon{opacity:.72}
  .drrow.hideon .iconpick,.drrow.hideon .dr-color,.drrow.hideon .dr-op,.drrow.hideon .dr-size,.drrow.hideon .dr-label,.drrow.hideon .opv{opacity:.4; pointer-events:none}
  /* consolidated HP-bar card: per-rarity grid + shared geometry footer */
  .hpgrid{display:grid; grid-template-columns:30px 64px 1fr 30px 1fr; gap:9px 11px; align-items:center; padding:4px 0 2px}
  .hpgrid input[type=checkbox]{margin:0; justify-self:center}
  .hpgrid .hph{font-size:10px; letter-spacing:.06em; text-transform:uppercase; color:var(--ink-faint); text-align:right}
  .hpgrid .hph:first-child{text-align:left}
  .hpgrid .hpr{font-size:12px; color:var(--ink)}
  .hpgrid .numin{width:100%; min-width:0; padding:5px 8px}
  .hpgrid input[type=color]{width:100%}
  .hpshared{display:flex; gap:16px; flex-wrap:wrap; margin-top:10px; padding-top:11px; border-top:1px dotted var(--line-soft)}
  .hpshared label{display:flex; align-items:center; gap:7px; font-size:11px; color:var(--ink-dim)}
  .hpshared .numin{width:62px}
  .delbtn{font-family:inherit; font-size:11px; color:var(--blood-bright); background:transparent; border:1px solid var(--line); border-radius:2px; padding:4px 9px; cursor:pointer; flex:none}
  .trow-ctl{display:flex; align-items:center; gap:9px; flex:none}

  /* ── SVG icon picker (replaces the plain shape <select>): a button showing the chosen icon's
       silhouette + name, opening a shared popup grid of icon previews. ── */
  .iconpick{display:inline-flex; align-items:center; gap:6px; min-width:104px; background:#0c0a07; border:1px solid var(--line); border-radius:2px; padding:3px 7px; cursor:pointer; flex:none}
  .iconpick:hover{border-color:var(--gold-deep)}
  .iconpick .ipreview{width:15px; height:15px; flex:none; display:inline-flex; color:var(--ink)}
  .iconpick .ipreview svg{width:15px; height:15px; display:block}
  .iconpick .ipname{font-size:11px; color:var(--ink); white-space:nowrap; overflow:hidden; text-overflow:ellipsis}
  .iconpick .ipcar{margin-left:auto; color:var(--ink-faint); font-size:8px}
  #iconPop{position:fixed; z-index:1000; display:none; background:var(--panel2); border:1px solid var(--gold-deep); border-radius:4px; box-shadow:var(--shadow); padding:8px; max-height:300px; overflow:auto}
  #iconPop.open{display:block}
  /* Add-rule picker modal: browse live entities + terrain tiles. */
  #pickPop{position:fixed; inset:0; z-index:1100; display:none; background:rgba(0,0,0,.62); padding:6vh 4vw}
  #pickPop.open{display:flex; justify-content:center; align-items:flex-start}
  .pickbox{display:flex; flex-direction:column; width:min(760px,100%); max-height:88vh; background:var(--panel); border:1px solid var(--gold-deep); border-radius:6px; box-shadow:var(--shadow); overflow:hidden}
  .pickhead{display:flex; align-items:center; gap:10px; padding:12px 14px; border-bottom:1px solid var(--line)}
  .pickhead #pickSearch{flex:1; font-family:inherit; font-size:13px; color:var(--ink); background:#0c0a07; border:1px solid var(--line); border-radius:3px; padding:8px 11px}
  .pickkinds{display:inline-flex; gap:3px}
  .pickclose{font-size:13px; color:var(--ink-dim); background:transparent; border:1px solid var(--line); border-radius:3px; padding:6px 10px; cursor:pointer}
  .pickclose:hover{color:var(--blood-bright); border-color:var(--blood)}
  .picklist{overflow:auto; padding:4px 0}
  .pickrow{display:flex; align-items:center; gap:10px; padding:7px 14px; cursor:pointer; border-bottom:1px dotted var(--line-soft)}
  .pickrow:hover{background:var(--panel2)}
  .pickbadge{flex:none; font-size:9px; text-transform:uppercase; letter-spacing:.05em; color:var(--ink-dim); background:#0c0a07; border:1px solid var(--line); border-radius:8px; padding:2px 7px; min-width:58px; text-align:center}
  .pickbadge.tile{color:var(--poi); border-color:var(--poi)}
  .pickbadge.entity{color:var(--gold)}
  .pickbadge.mod{color:#26d9c0; border-color:#1c9e8c}
  .pickcount{flex:none; font-size:10px; color:var(--ink-dim); font-family:"Cinzel","Georgia",serif}
  .picknm{flex:none; font-weight:600; color:var(--ink); max-width:230px; overflow:hidden; text-overflow:ellipsis; white-space:nowrap}
  .picksub{flex:1; min-width:0; color:var(--ink-faint); font-size:11px; overflow:hidden; text-overflow:ellipsis; white-space:nowrap}
  .pickrar{flex:none; font-size:10px; color:var(--rare)}
  .pickempty{padding:24px 14px; color:var(--ink-faint); font-style:italic; text-align:center}
  .pickfoot{padding:9px 14px; border-top:1px solid var(--line); color:var(--ink-faint); font-size:11px}
  /* Landmarks tab rows */
  .lmrow{display:flex; align-items:center; gap:10px; padding:6px 0; border-bottom:1px dotted var(--line-soft)}
  .lmbadge{flex:none; min-width:48px; text-align:center; font-size:9px; text-transform:uppercase; letter-spacing:.05em; color:var(--ink-dim); border:1px solid var(--line); border-radius:8px; padding:2px 6px}
  .lmbadge.user{color:var(--gold); border-color:var(--gold-deep)}
  .lmbadge.hidden{color:var(--blood-bright); border-color:var(--blood)}
  .lmarea{flex:none; min-width:64px; font-size:11px; color:var(--ink-dim); font-family:"Consolas",monospace}
  .lmlabel{flex:none; width:200px}
  .lmpath{flex:1; min-width:0; color:var(--ink-faint); font-size:11px; overflow:hidden; text-overflow:ellipsis; white-space:nowrap; font-family:"Consolas",monospace}
  .lmrow.sup .lmlabel,.lmrow.sup .lmpath{opacity:.5}
  .ipop-grid{display:grid; grid-template-columns:repeat(6,38px); gap:4px}
  .ipop-cell{display:flex; flex-direction:column; align-items:center; justify-content:center; gap:3px; width:38px; height:40px; border:1px solid transparent; border-radius:3px; cursor:pointer; color:var(--ink)}
  .ipop-cell:hover{border-color:var(--gold); background:#0c0a07}
  .ipop-cell.sel{border-color:var(--gold-bright); background:#0c0a07}
  .ipop-cell svg{width:20px; height:20px; display:block}
  .ipop-cell .cn{font-size:7px; line-height:1; color:var(--ink-faint); max-width:36px; overflow:hidden; text-overflow:ellipsis; white-space:nowrap}
  .delbtn:hover{border-color:var(--blood-bright)}
  .addbtn{font-family:"Cinzel","Georgia",serif; font-size:11px; letter-spacing:.1em; color:var(--gold-bright); background:transparent; border:1px dashed var(--gold-deep); border-radius:3px; padding:8px 14px; cursor:pointer; width:100%; margin-top:4px}
  .addbtn:hover{background:rgba(200,160,73,.07)}

  /* ── dashboard nav list ── */
  .navrow{display:flex; align-items:center; gap:12px; padding:9px 12px; border:1px solid var(--line-soft); border-radius:3px; margin-bottom:6px; background:var(--panel); cursor:pointer}
  .navrow:hover{border-color:var(--gold-deep)}
  .navrow.sel{border-color:var(--gold); background:rgba(200,160,73,.07)}
  .navbtn{width:18px; height:18px; flex:none; border:1px solid var(--ink-faint); border-radius:50%; display:flex; align-items:center; justify-content:center; font-size:11px; color:#120d06; line-height:1}
  .navrow:not(.sel) .navbtn{color:var(--ink-faint)}
  .navname{flex:1; min-width:0; color:var(--ink); overflow:hidden; text-overflow:ellipsis; white-space:nowrap; font-family:"Spectral","Georgia",serif; font-size:14px}
  .navrow.sel .navname{color:var(--gold-bright)}
  .navtag{font-size:9px; letter-spacing:.12em; text-transform:uppercase; color:var(--ink-faint); border:1px solid var(--line-soft); border-radius:10px; padding:2px 8px; flex:none}
  .navdist{font-family:"Cinzel","Georgia",serif; color:var(--ink-dim); font-size:13px; min-width:48px; text-align:right; flex:none}
</style>
</head>
<body>
<a id="updateBanner" href="#" target="_blank" rel="noopener" hidden
   style="display:none;align-items:center;gap:10px;padding:9px 16px;margin:0;background:#e0b341;color:#1a1400;font-weight:600;text-decoration:none">
  <span>&#x2B06; Update available</span><span id="updateMsg" style="font-weight:400"></span><span style="margin-left:auto;text-decoration:underline">Download &rarr;</span>
</a>
<div class="shell">
  <header>
    <div class="mark">
      <h1>POE2RADAR <small style="font-size:.5em;font-weight:600;opacity:.7;letter-spacing:0">繁中增強版</small></h1>
    </div>
    <div class="hgap"></div>
    <div class="area-chip" id="areaChip">— <b>·</b></div>
    <div class="conn" id="conn"><span class="dot"></span><span id="connTxt">offline</span></div>
  </header>

  <div class="body">
    <aside>
      <div class="vital">
        <div class="vlabel"><span>Life</span><span class="num" id="hpNum">—</span></div>
        <div class="bar hp"><i id="hpBar" style="width:0"></i></div>
      </div>
      <div class="vital">
        <div class="vlabel"><span>Energy Shield</span><span class="num" id="esNum">—</span></div>
        <div class="bar es"><i id="esBar" style="width:0"></i></div>
      </div>
      <div class="vital">
        <div class="vlabel"><span>Mana</span><span class="num" id="mpNum">—</span></div>
        <div class="bar mana"><i id="mpBar" style="width:0"></i></div>
      </div>

      <div class="sect">Zone</div>
      <div class="kv"><span>Area</span><span id="kAreaName">—</span></div>
      <div class="kv"><span>Area code</span><span id="kArea">—</span></div>
      <div class="kv"><span>Act / Level</span><span id="kAlvl">—</span></div>
      <div class="kv"><span>Map open</span><span id="kMap">—</span></div>
      <div class="kv"><span>Auto-flask</span><span id="kFlask">—</span></div>
      <div id="zoneNotes" class="znotes" hidden></div>

      <div class="sect">Census</div>
      <div class="tally">
        <div class="t"><div class="n" id="cEnt">0</div><div class="l">Entities</div></div>
        <div class="t"><div class="n" id="cPoi">0</div><div class="l">Points of Int.</div></div>
        <div class="t"><div class="n" id="cMon">0</div><div class="l">Monsters</div></div>
        <div class="t"><div class="n" id="cLm">0</div><div class="l">Landmarks</div></div>
      </div>

      <div id="monoCard" hidden>
        <div class="sect">Monolith Rewards</div>
        <div id="monoList" class="znotes" style="display:block"></div>
      </div>

      <div style="height:24px"></div>
    </aside>

    <main>
      <div class="tabs">
        <button class="tab on" data-tab="filters">Rules</button>
        <button class="tab" data-tab="landmarks">Landmarks</button>
        <button class="tab" data-tab="atlas">Atlas</button>
        <button class="tab" data-tab="expedition">Expedition</button>
        <button class="tab" data-tab="value">Item Value</button>
        <button class="tab" data-tab="stash">Stash Value</button>
        <button class="tab" data-tab="maps">Map Statistics</button>
        <button class="tab" data-tab="settings">Settings</button>
      </div>

      <section class="view" data-view="filters">
        <div class="panel-grid">
          <div class="card" style="grid-column:1/-1">
            <h3>Display Rules <span class="tag">&middot; one ordered ruleset &mdash; first match wins</span></h3>
            <div class="row"><div class="rl hint-row" data-i18n="drIntro">The single source of truth for how every entity draws. Each entity is matched <b>top&ndash;to&ndash;bottom</b>; the <b>first enabled rule that matches</b> decides everything &mdash; its icon &amp; color, whether it&rsquo;s hidden, whether it shows an HP bar, and whether it&rsquo;s auto-pathed. Reorder with &#9650;/&#9660; to change precedence. A rule matches on any mix of <i>type, metadata terms, monster mods (auras/buffs), rarity, reaction, life, chest/POI/encounter state</i>; a blank condition means &ldquo;any&rdquo;. No more conflicting filters &mdash; if two rules could match, the higher one wins.</div></div>
            <div id="drList"></div>
            <div class="controls" style="margin:8px 0 0">
              <button class="addbtn" id="drPick" style="width:auto;margin:0;padding:9px 16px">+ Add from game data…</button>
              <button class="addbtn" id="drAdd" style="width:auto;margin:0;padding:9px 16px">+ Add blank rule</button>
            </div>
          </div>
          <div class="card" style="grid-column:1/-1">
            <h3>Hidden <span class="tag">&middot; cull entirely from radar, list &amp; nav</span></h3>
            <div class="row"><div class="rl hint-row" data-i18n="hiddenIntro">A stronger cut than a Hide rule: entities whose metadata contains a pattern (or matches a <code>*</code>/<code>?</code> glob) are removed <i>everywhere</i> &mdash; overlay, entity list, and navigation &mdash; before the display rules even run.</div></div>
            <div id="hideList" class="controls" style="margin:8px 0 14px"></div>
            <div class="controls" style="margin:0">
              <input type="search" id="hidePattern" placeholder="pattern or glob to hide (e.g. AbyssCrack, *Daemon*)">
              <button class="addbtn" id="hideAdd" style="width:auto;margin:0;padding:8px 16px">+ Hide</button>
            </div>
          </div>
        </div>
        <div style="margin-top:18px; height:14px"><span class="saved" id="savedMsgF">&#10003; saved to config</span></div>
      </section>

      <section class="view" data-view="landmarks" hidden>
        <div class="panel-grid">
          <div class="card" style="grid-column:1/-1">
            <h3>Landmarks <span class="tag">&middot; curated map labels &mdash; view, fix, share</span></h3>
            <div class="row"><div class="rl hint-row" data-i18n="lmIntro">The built-in &ldquo;known&rdquo; map features (boss arenas, exits, loot, waypoints&hellip;), labelled per area. Rename a wrong label, add your own, or hide a bad entry. <b>Export</b> a corrected list to share or submit for baking into a release; <b>Import</b> to load one. (For how a tile <i>draws</i> — icon/color/hide — use a Tile rule on the Rules tab; this is just the labels.)</div></div>
            <div class="controls" style="margin:6px 0 12px">
              <input type="search" id="lmSearch" placeholder="filter by area / tile / label…">
              <button class="chip on" id="lmAreaOnly">This area only</button>
              <span style="flex:1"></span>
              <button class="addbtn" id="lmImport" style="width:auto;margin:0;padding:8px 14px">Import…</button>
              <button class="addbtn" id="lmExport" style="width:auto;margin:0;padding:8px 14px">Export</button>
            </div>
            <div id="lmList"></div>
            <div class="mechrow">
              <div class="top">
                <input class="mname" id="lmArea" placeholder="area (e.g. P2_3, or *)" style="max-width:150px">
                <input class="mname" id="lmPat" placeholder="tile path / pattern">
                <input class="mname" id="lmLabel" placeholder="label">
                <button class="addbtn" id="lmAdd" style="width:auto;margin:0;padding:8px 16px">+ Add</button>
              </div>
            </div>
          </div>
        </div>
        <div style="margin-top:18px; height:14px"><span class="saved" id="savedMsgL">&#10003; saved to config</span></div>
      </section>

      <section class="view" data-view="atlas" hidden>
        <div class="panel-grid">
          <div class="card" style="grid-column:1/-1">
            <h3 style="display:flex;align-items:center;gap:10px">Atlas
              <span class="tag" id="atlasStatus">&mdash;</span>
              <span style="flex:1"></span>
              <button class="chip" id="atlasRefresh" title="Re-read the open Atlas">&#8635; Refresh</button>
              <button class="chip" id="atlasHelp" title="How it works" style="width:28px;padding:6px 0;text-align:center">?</button>
            </h3>

            <!-- help popover (collapsed by default) -->
            <div id="atlasHelpBox" hidden class="hint-row" data-i18n="atlasHelp" style="margin:0 0 10px;padding:9px 11px;border:1px solid var(--line);border-radius:6px;line-height:1.6">
              Open the Atlas in-game, then <b>Refresh</b>. Each row is a map type or rolled content read from memory.
              Per row toggle <b>&#9745; Highlight</b> (ring it in-game), <b style="color:#3ddc97">&#8674; Nav</b> (draw a route to it),
              <b style="color:#e0b341">&#10148; Arrow</b> (edge pointer when off-screen) &mdash; independent. Click any column header to sort.
              Hover a tile in-game + press <b>F10</b> to inspect it.
            </div>

            <!-- quick presets -->
            <div class="controls" id="atlasPresets" style="gap:6px;margin:0 0 8px;flex-wrap:wrap">
              <span class="hint-row" style="opacity:.7;margin-right:2px">Quick&nbsp;set:</span>
              <button class="chip" data-preset="castles">Castles</button>
              <button class="chip" data-preset="outposts">Outposts</button>
              <button class="chip" data-preset="citadels">&#9733; Citadels</button>
              <button class="chip" data-preset="deadly">&#9760; Deadly Boss</button>
              <button class="chip" data-preset="bosses">Bosses</button>
              <button class="chip" data-preset="towers">Towers</button>
              <button class="chip" data-preset="uniques">Uniques</button>
            </div>

            <!-- display options (#3 declutter / #5 content icons) — persisted via /api/settings -->
            <div class="controls" id="atlasOpts" style="gap:14px;margin:0 0 8px;flex-wrap:wrap;font-size:12px">
              <label title="Hide maps you've already completed (declutter)"><input type="checkbox" data-atset="atlasHideCompleted"> Hide completed</label>
              <label title="Hide maps you can run right now"><input type="checkbox" data-atset="atlasHideAccessible"> Hide accessible</label>
              <label title="Draw in-game content art above tracked + fogged maps"><input type="checkbox" data-atset="atlasShowContentIcons"> Content icons</label>
              <label title="Content icon size (px)">Icon size <input type="number" data-atset="atlasContentIconSize" min="12" max="64" step="1" style="width:56px"></label>
              <label title="Spacing of the directional arrows along routes">Arrow spacing <input type="number" data-atset="atlasRouteArrowSpacing" min="1.5" max="18" step="0.5" style="width:56px"></label>
            </div>

            <!-- active rules (removable chips) -->
            <div id="atlasActive" style="margin:0 0 8px"></div>

            <!-- group filter + search -->
            <div class="controls" style="gap:6px;margin:0 0 8px;flex-wrap:wrap">
              <button class="chip on" data-group="all">All</button>
              <button class="chip" data-group="Kind">Kind</button>
              <button class="chip" data-group="Type">Type</button>
              <button class="chip" data-group="Content">Content</button>
              <button class="chip" data-group="Map">Map</button>
              <span style="flex:1"></span>
              <button class="chip" id="atlasHlSelOnly">Active only</button>
              <button class="chip" id="atlasHlClear">Clear all</button>
              <input type="search" id="atlasHlFilter" placeholder="search&hellip;" style="width:160px">
            </div>

            <div id="atlasHlTable" style="max-height:460px;overflow:auto;border:1px solid var(--line);border-radius:6px">
              <span class="hint-row" style="padding:8px;display:block">Open the Atlas in-game + Refresh to list filters.</span>
            </div>
          </div>

          <!-- #7 colour groups: a named set of map names that all draw in one ring/label colour. -->
          <div class="card" style="grid-column:1/-1">
            <h3 style="display:flex;align-items:center;gap:10px">Map colour groups
              <span class="hint-row" style="opacity:.7;font-weight:400">recolour a whole category at once (Citadels, Halls, Uniques&hellip;)</span>
              <span style="flex:1"></span>
              <button class="chip" id="atlasGroupAdd">+ Add group</button>
            </h3>
            <div id="atlasGroups"></div>
          </div>
        </div>
      </section>

      <section class="view" data-view="expedition" hidden>
        <div class="panel-grid">
          <div class="card" style="grid-column:1/-1">
            <h3 style="display:flex;align-items:center;gap:10px;flex-wrap:wrap">Expedition Explosive Planner
              <span class="tag" id="expStatus">no encounter</span>
              <span style="flex:1"></span>
              <button class="addbtn" id="expStart" style="width:auto;margin:0;padding:7px 14px">&#9654; Start Search</button>
              <button class="chip" id="expStop" style="padding:7px 12px" hidden>&#9632; Stop</button>
              <button class="chip" id="expClear" style="padding:7px 12px">&#10005; Clear</button>
            </h3>
            <div class="row"><div class="rl hint-row">All Expedition settings and scoring live here in the web app. The in-game overlay strictly renders <b>explosive blast circles, pathing lines (#1&ndash;#N), and red X markers on avoided remnants</b>.</div></div>
            <div id="expSummary" class="controls" style="margin:6px 0 10px;gap:10px;flex-wrap:wrap"></div>
            <div id="expStepsWrap" hidden>
              <div style="font-size:12px;opacity:.75;margin:6px 0 4px" id="expScoreHdr"></div>
              <div style="overflow-x:auto"><table id="expStepsTbl" style="width:100%;border-collapse:collapse;font-size:12px;font-family:monospace"></table></div>
            </div>
            <div id="expRemnantsWrap" hidden style="margin-top:10px">
              <div style="font-size:12px;opacity:.75;margin-bottom:4px">Detected Remnants in Area</div>
              <div id="expRemnantsList" style="display:grid;grid-template-columns:repeat(auto-fill,minmax(290px,1fr));gap:6px;font-size:11px"></div>
            </div>
          </div>

          <div class="card" style="grid-column:1/-1">
            <h3>Bricking / Danger Remnants <span class="tag">&middot; avoided by planner &amp; marked with a red X</span></h3>
            <div class="row"><div class="rl hint-row">Toggle mods that brick or threaten your build. Highlighted with a dot when present in your current Expedition.</div></div>
            <div id="expDangerChips" class="controls" style="flex-wrap:wrap;gap:6px;margin-top:6px"></div>
          </div>

          <div class="card">
            <h3>Overlay &amp; Explosives</h3>
            <div class="row"><div class="rl">Enable Expedition overlay</div>
              <label class="sw"><input type="checkbox" data-exp="enabled"><span class="track"></span><span class="knob"></span></label></div>
            <div class="row"><div class="rl">Planned explosive circles<small>purple blast rings for suggested placements</small></div>
              <span class="trow-ctl"><input type="color" class="i-color" data-expc="plannedCircleColor"><label class="sw"><input type="checkbox" data-exp="showPlannedCircles"><span class="track"></span><span class="knob"></span></label></span></div>
            <div class="row"><div class="rl">Placed explosive circles<small>live blast rings for charges you placed</small></div>
              <span class="trow-ctl"><input type="color" class="i-color" data-expc="placedCircleColor"><label class="sw"><input type="checkbox" data-exp="showPlacedCircles"><span class="track"></span><span class="knob"></span></label></span></div>
            <div class="row"><div class="rl">Merge overlapping circles<small>draw outer perimeter only</small></div>
              <label class="sw"><input type="checkbox" data-exp="mergeOverlappingCircles"><span class="track"></span><span class="knob"></span></label></div>
            <div class="row"><div class="rl">Pathing in 3D world<small>connect Detonator &rarr; #1 &rarr; #N</small></div>
              <span class="trow-ctl"><input type="color" class="i-color" data-expc="worldPathColor"><label class="sw"><input type="checkbox" data-exp="showPathInWorld"><span class="track"></span><span class="knob"></span></label></span></div>
            <div class="row"><div class="rl">Pathing on large map</div>
              <span class="trow-ctl"><input type="color" class="i-color" data-expc="mapPathColor"><label class="sw"><input type="checkbox" data-exp="showPathOnMap"><span class="track"></span><span class="knob"></span></label></span></div>
            <div class="row"><div class="rl">Red X on bricking remnants<small>shows why the path curves away</small></div>
              <label class="sw"><input type="checkbox" data-exp="showWarningRemnants"><span class="track"></span><span class="knob"></span></label></div>
            <div class="row"><div class="rl">Hide A* nav lines in Grand Expeditions<small>keeps monolith reward values visible without path clutter</small></div>
              <label class="sw"><input type="checkbox" data-exp="hideNavPathsInExpedition"><span class="track"></span><span class="knob"></span></label></div>
            <div class="row"><div class="rl">Calculate path hotkey<small>starts the read-only explosive planner during an active Expedition</small></div>
              <select class="numin" style="width:100px" data-exps="calculateHotkey">
                <option value="None">None</option><option value="F1">F1</option><option value="F2">F2</option>
                <option value="F3">F3</option><option value="F4">F4</option><option value="F5">F5</option>
                <option value="Insert">Insert</option><option value="Home">Home</option><option value="End">End</option>
                <option value="PageUp">PageUp</option><option value="PageDown">PageDown</option><option value="Pause">Pause</option>
                <option value="Numpad0">Numpad0</option><option value="Numpad1">Numpad1</option><option value="Numpad2">Numpad2</option>
                <option value="Numpad3">Numpad3</option><option value="Numpad4">Numpad4</option><option value="Numpad5">Numpad5</option>
                <option value="Numpad6">Numpad6</option><option value="Numpad7">Numpad7</option><option value="Numpad8">Numpad8</option><option value="Numpad9">Numpad9</option>
              </select></div>
            <div class="row"><div class="rl">Explosives override<small>0 = auto-read from HUD</small></div>
              <input class="numin" type="number" step="1" min="0" max="40" data-expn="explosivesOverride"></div>
            <div class="row"><div class="rl">Radius override (grid)<small>0 = auto (30 + area %)</small></div>
              <input class="numin" type="number" step="1" min="0" max="200" data-expn="radiusOverrideGrid"></div>
            <div class="row"><div class="rl">Range override (grid)<small>0 = auto (87 + area %)</small></div>
              <input class="numin" type="number" step="1" min="0" max="300" data-expn="rangeOverrideGrid"></div>
            <div class="row"><div class="rl">Search time (seconds)</div>
              <input class="numin" type="number" step="0.5" min="0.5" max="30" data-expn="maxSearchSeconds"></div>
            <div class="row"><div class="rl">Search threads</div>
              <input class="numin" type="number" step="1" min="1" max="4" data-expn="searchThreads"></div>
          </div>

          <div class="card">
            <h3>Target Weights</h3>
            <div class="row"><div class="rl">Monolith value weight (per 1 ex)<small>high-value monoliths (e.g. 222 ex) pull the explosive path</small></div><input class="numin" type="number" step="0.1" min="0" max="10" data-expn="monolithExWeight"></div>
            <div class="row"><div class="rl">Runic Monster (map)</div><input class="numin" type="number" step="0.1" min="0" max="20" data-expn="runicMonsterWeight"></div>
            <div class="row"><div class="rl">Runic Monster (logbook)</div><input class="numin" type="number" step="0.1" min="0" max="20" data-expn="runicMonsterLogbookWeight"></div>
            <div class="row"><div class="rl">Normal Monster</div><input class="numin" type="number" step="0.1" min="0" max="10" data-expn="normalMonsterWeight"></div>
            <div class="row"><div class="rl">Currency Chest</div><input class="numin" type="number" step="0.1" min="0" max="20" data-expn="chestCurrencyWeight"></div>
            <div class="row"><div class="rl">League / Artifact Chest</div><input class="numin" type="number" step="0.1" min="0" max="20" data-expn="chestLeagueWeight"></div>
            <div class="row"><div class="rl">Waystone / Map Chest</div><input class="numin" type="number" step="0.1" min="0" max="20" data-expn="chestMapsWeight"></div>
            <div class="row"><div class="rl">Unique Chest</div><input class="numin" type="number" step="0.1" min="0" max="20" data-expn="chestUniquesWeight"></div>
            <div class="row"><div class="rl">Other Chests</div><input class="numin" type="number" step="0.1" min="0" max="20" data-expn="chestOtherWeight"></div>
            <div class="row"><div class="rl">Logbook Cave (Runic &times; / Artifact &times;)</div>
              <span class="trow-ctl"><input class="numin" type="number" step="1" min="0" max="20" data-expn="logbookCaveRunicMul" style="width:54px"><input class="numin" type="number" step="1" min="0" max="20" data-expn="logbookCaveArtifactMul" style="width:54px"></span></div>
            <div class="row"><div class="rl">Logbook Boss (Runic &times;)</div><input class="numin" type="number" step="1" min="0" max="30" data-expn="logbookBossRunicMul"></div>
            <div class="controls" style="margin-top:10px">
              <button class="chip" id="expReset">Reset Defaults</button>
              <span class="saved" id="savedMsgExp">&#10003; saved</span>
            </div>
          </div>

          <div class="card" style="grid-column:1/-1">
            <h3>Remnant Upside Modifiers <span class="tag">&middot; Multiplier &times; (1 + Increase) applied to same &amp; later explosives</span></h3>
            <div id="expUpsideTable" style="display:grid;grid-template-columns:repeat(auto-fill,minmax(260px,1fr));gap:8px;margin-top:6px"></div>
          </div>
        </div>
      </section>

      <section class="view" data-view="settings" hidden>
        <div class="panel-grid">
          <div class="card">
            <h3>Radar Display</h3>
            <div class="row"><div class="rl">Language<small>dashboard, overlay &amp; game names &mdash; English or 繁體中文 (reloads this page)</small></div>
              <select class="numin selin" id="langSel" data-set="language">
                <option value="en">English</option>
                <option value="zh-TW">繁體中文</option>
              </select></div>
            <div class="row"><div class="rl">Show terrain<small>walkable-terrain bitmap</small></div>
              <label class="sw"><input type="checkbox" data-set="showTerrain"><span class="track"></span><span class="knob"></span></label></div>
            <div class="row"><div class="rl">Distant entities<small>Read the sleeping entity map for far monsters, chests and Abyss markers (experimental)</small></div>
              <label class="sw"><input type="checkbox" data-set="showDistantEntities"><span class="track"></span><span class="knob"></span></label></div>
            <div class="row"><div class="rl">Remember Abyss markers<small>retain observed pits, cracks and depths entrances until leaving the area; display rules still apply</small></div>
              <label class="sw"><input type="checkbox" data-set="rememberAbyssMarkers"><span class="track"></span><span class="knob"></span></label></div>
            <div class="row"><div class="rl">Room landmarks<small>Discover campaign objectives from AreaGraph rooms (experimental)</small></div>
              <label class="sw"><input type="checkbox" data-set="showRoomLandmarks"><span class="track"></span><span class="knob"></span></label></div>
            <div class="row"><div class="rl">Community landmarks<small>additional area-scoped tile and live entity targets</small></div>
              <label class="sw"><input type="checkbox" data-set="showCommunityLandmarks"><span class="track"></span><span class="knob"></span></label></div>
            <div class="row"><div class="rl">Auto-select community targets<small>on first area entry when category Auto-Radar is off</small></div>
              <label class="sw"><input type="checkbox" data-set="autoRouteCommunityLandmarks"><span class="track"></span><span class="knob"></span></label></div>
            <div class="row"><div class="rl">Clean objective markers<small>prefer precise live targets, suppress duplicates and retire completed objectives</small></div>
              <label class="sw"><input type="checkbox" data-set="cleanObjectiveMarkers"><span class="track"></span><span class="knob"></span></label></div>
            <div class="row"><div class="rl">Battlefield advisor<small>Suggest troop placement from enemy traits, tags and resistances (experimental)</small></div>
              <label class="sw"><input type="checkbox" data-set="battlefieldAdvisorEnabled"><span class="track"></span><span class="knob"></span></label></div>
            <div class="row"><div class="rl">Reserve siege slot<small>Reserve B3 for siege in the placement plan</small></div>
              <label class="sw"><input type="checkbox" data-set="battlefieldReserveSiege"><span class="track"></span><span class="knob"></span></label></div>
            <div class="row"><div class="rl">Show player blip<small>blue dot marking your own position</small></div>
              <label class="sw"><input type="checkbox" data-set="showPlayerBlip"><span class="track"></span><span class="knob"></span></label></div>
            <div class="row"><div class="rl">Always show overlay<small>draw even when PoE2 isn&rsquo;t focused (e.g. while tweaking this dashboard); auto-flask stays focus-gated</small></div>
              <label class="sw"><input type="checkbox" data-set="alwaysShowOverlay"><span class="track"></span><span class="knob"></span></label></div>
            <div class="row"><div class="rl">Hide junk entities<small>suppress cosmetic / FX / daemon dots</small></div>
              <label class="sw"><input type="checkbox" data-set="hideJunk"><span class="track"></span><span class="knob"></span></label></div>
            <div class="row"><div class="rl">Navigation paths<small>draw A&#42; routes to selected landmarks</small></div>
              <label class="sw"><input type="checkbox" data-set="showPath"><span class="track"></span><span class="knob"></span></label></div>
            <div class="row"><div class="rl">Partial navigation routes<small>stop at the closest reachable point if a full path is unavailable</small></div>
              <label class="sw"><input type="checkbox" data-set="allowPartialRoutes"><span class="track"></span><span class="knob"></span></label></div>
            <div class="row"><div class="rl">Curated landmark names<small>community labels (boss / reward / exits)</small></div>
              <label class="sw"><input type="checkbox" data-set="useCuratedLandmarks"><span class="track"></span><span class="knob"></span></label></div>
            <div class="row"><div class="rl">Overlay FPS cap<small>lower = less load on the game; 60 is smooth for a radar (15&ndash;360)</small></div>
              <input class="numin" type="number" step="1" min="15" max="360" data-set="fpsCap"></div>
          </div>
          <div class="card">
            <h3>Campaign Auto-Radar</h3>
            <div class="row"><div class="rl">Automatic routes<small>includes room and community objectives; updates as targets are discovered</small></div><label class="sw"><input type="checkbox" data-ar="enabled"><span class="track"></span><span class="knob"></span></label></div>
            <div class="row"><div class="rl">Exits &amp; entrances</div><label class="sw"><input type="checkbox" data-ar="transitions"><span class="track"></span><span class="knob"></span></label></div>
            <div class="row"><div class="rl">Bosses</div><label class="sw"><input type="checkbox" data-ar="bosses"><span class="track"></span><span class="knob"></span></label></div>
            <div class="row"><div class="rl">Waypoints</div><label class="sw"><input type="checkbox" data-ar="waypoints"><span class="track"></span><span class="knob"></span></label></div>
            <div class="row"><div class="rl">Checkpoints</div><label class="sw"><input type="checkbox" data-ar="checkpoints"><span class="track"></span><span class="knob"></span></label></div>
            <div class="row"><div class="rl">Campaign rewards<small>passives, permanent bonuses and quest rewards</small></div><label class="sw"><input type="checkbox" data-ar="rewards"><span class="track"></span><span class="knob"></span></label></div>
            <div class="row"><div class="rl">Mechanics</div><label class="sw"><input type="checkbox" data-ar="mechanics"><span class="track"></span><span class="knob"></span></label></div>
            <div class="row"><div class="rl hint-row">Manual route choices remain available. F7 clears routes in the current instance; toggling Auto-Radar again resumes discovery.</div></div>
          </div>
          <div class="card">
            <h3>Monster HP Bars <span class="tag">&middot; by rarity</span></h3>
            <div class="row"><div class="rl hint-row" data-i18n="hpIntro">Toggle the bar on/off per rarity with the <b>On</b> checkbox &mdash; uncheck all to disable HP bars entirely, or leave only the rarities you want. The rest sets the bar <i>geometry</i> per rarity.</div></div>
            <div class="hpgrid">
              <span class="hph">On</span><span class="hph">Rarity</span><span class="hph">Width</span><span class="hph">Border</span><span class="hph">Thick</span>
              <input type="checkbox" data-set="hpBarNormal">
              <span class="hpr">Normal</span>
              <input class="numin" type="number" step="1" min="4" data-hp="widthNormal">
              <input type="color" class="i-color" data-hpcolor="borderColorNormal">
              <input class="numin" type="number" step="0.5" min="0" max="20" data-hp="borderNormal">
              <input type="checkbox" data-set="hpBarMagic">
              <span class="hpr" style="color:var(--magic)">Magic</span>
              <input class="numin" type="number" step="1" min="4" data-hp="widthMagic">
              <input type="color" class="i-color" data-hpcolor="borderColorMagic">
              <input class="numin" type="number" step="0.5" min="0" max="20" data-hp="borderMagic">
              <input type="checkbox" data-set="hpBarRare">
              <span class="hpr" style="color:var(--rare)">Rare</span>
              <input class="numin" type="number" step="1" min="4" data-hp="widthRare">
              <input type="color" class="i-color" data-hpcolor="borderColorRare">
              <input class="numin" type="number" step="0.5" min="0" max="20" data-hp="borderRare">
              <input type="checkbox" data-set="hpBarUnique">
              <span class="hpr" style="color:var(--unique)">Unique</span>
              <input class="numin" type="number" step="1" min="4" data-hp="widthUnique">
              <input type="color" class="i-color" data-hpcolor="borderColorUnique">
              <input class="numin" type="number" step="0.5" min="0" max="20" data-hp="borderUnique">
            </div>
            <div class="hpshared">
              <label>Height<input class="numin" type="number" step="1" min="1" max="30" data-hp="height"></label>
              <label>Offset X<input class="numin" type="number" step="1" data-hp="offsetX"></label>
              <label>Offset Y<input class="numin" type="number" step="1" data-hp="offsetY"></label>
            </div>
            <div class="row"><div class="rl hint-row">Bar fill follows the monster icon color; set border color &amp; thickness per rarity (thickness 0 = no border). Offset Y negative = above the mob.</div></div>
          </div>
          <div class="card">
            <h3>Terrain <span class="tag">&middot; walkable overlay</span></h3>
            <div class="row"><div class="rl">Interior fill<small>wash over walkable cells</small></div>
              <span class="trow-ctl">
                <input type="color" class="i-color" data-tcolor="interiorColor">
                <input type="range" class="op" min="0" max="100" data-topacity="interiorOpacity">
                <span class="opv" data-topv="interiorOpacity">—</span></span></div>
            <div class="row"><div class="rl" style="color:var(--poi)">Wall edge<small>outlines around rooms</small></div>
              <span class="trow-ctl">
                <input type="color" class="i-color" data-tcolor="edgeColor">
                <input type="range" class="op" min="0" max="100" data-topacity="edgeOpacity">
                <span class="opv" data-topv="edgeOpacity">—</span></span></div>
            <div class="row"><div class="rl hint-row">Edits rebuild the terrain bitmap; use &ldquo;Show terrain&rdquo; above to hide it entirely.</div></div>
          </div>
          <div class="card">
            <h3>Map Calibration</h3>
            <div class="row"><div class="rl">Scale multiplier<small>projection scale of the map overlay</small></div>
              <input class="numin" type="number" step="0.01" data-set="scaleMul"></div>
            <div class="row"><div class="rl">Offset X</div><input class="numin" type="number" step="1" data-set="offX"></div>
            <div class="row"><div class="rl">Offset Y</div><input class="numin" type="number" step="1" data-set="offY"></div>
            <div class="row"><div class="rl hint-row">Adjust here &mdash; changes apply live (no in-game hotkeys).</div></div>
          </div>
          <div class="card">
            <h3>Auto-Flask</h3>
            <div class="row"><div class="rl">Life flask triggers on<small>which pool the life flask key watches &mdash; ES is ignored if your build has none</small></div>
              <select class="numin selin" data-set="lifeFlaskMode">
                <option value="Health">Health %</option>
                <option value="EnergyShield">Energy Shield %</option>
                <option value="Either">Either (HP or ES)</option>
              </select></div>
            <div class="row"><div class="rl">Life threshold %<small>tap life flask below this Life %</small></div>
              <input class="numin" type="number" step="1" min="0" max="300" data-set="lifeThresholdPct"></div>
            <div class="row"><div class="rl">ES threshold %<small>tap life flask below this Energy Shield % (ES / Either modes)</small></div>
              <input class="numin" type="number" step="1" min="0" max="100" data-set="esThresholdPct"></div>
            <div class="row"><div class="rl">Mana threshold %<small>tap mana flask below this Mana %</small></div>
              <input class="numin" type="number" step="1" min="0" max="300" data-set="manaThresholdPct"></div>
            <div class="row"><div class="rl">Life flask key</div>
              <input class="numin keyin" type="text" maxlength="1" data-set="lifeKey"></div>
            <div class="row"><div class="rl">Mana flask key</div>
              <input class="numin keyin" type="text" maxlength="1" data-set="manaKey"></div>
            <div class="row"><div class="rl">Life cooldown<small>min ms between life taps</small></div>
              <input class="numin" type="number" step="100" min="0" data-set="lifeCooldownMs"></div>
            <div class="row"><div class="rl">Mana cooldown<small>min ms between mana taps</small></div>
              <input class="numin" type="number" step="100" min="0" data-set="manaCooldownMs"></div>
            <div class="row"><div class="rl hint-row">F8 toggles auto-flask in-game. Status: <span id="flaskState">&mdash;</span></div></div>
          </div>
        </div>
        <div style="margin-top:18px; height:14px"><span class="saved" id="savedMsg">&#10003; saved to config</span></div>
      </section>

      <section class="view" data-view="stash" hidden>
        <div class="panel-grid">
          <div class="card" style="grid-column:1/-1">
            <h3>Stash Value <span class="tag">&middot; fixed-price items &middot; poe.ninja</span></h3>
            <div class="row"><div class="rl hint-row">Open the stash in the game. Special tabs (currency, gems, fragments, essences…) count once opened this session; normal tabs count as you flip through them. Currency, omens, runes, essences, fragments and other items priced by name are added up; magic, rare and unique items are left out because their price depends on their mods.</div></div>
            <div class="row"><div class="rl">Start over<small>forget the normal tabs collected so far, e.g. after moving items around</small></div>
              <button class="addbtn" id="stClear" style="width:auto;margin:0;padding:9px 16px">Clear</button></div>
            <div class="row"><div class="rl">Total<small><span>Special tabs read:</span> <span id="stTabs" data-noi18n-text>0</span> &middot; <span>Normal tabs read:</span> <span id="stNormal" data-noi18n-text>0</span> &middot; <span>Items without a price:</span> <span id="stUnpriced" data-noi18n-text>0</span></small></div>
              <span id="stTotal" data-noi18n-text style="font-size:22px;color:var(--gold-bright)">&mdash;</span></div>
            <div id="stList"></div>
          </div>
          <div class="card" style="grid-column:1/-1">
            <h3>Value Over Time <span class="tag">&middot; in Divine Orbs at each moment&rsquo;s prices</span></h3>
            <div class="row"><div class="rl hint-row">A snapshot is saved every 5 minutes while the radar runs (when nothing changed, every 30 minutes). What was read is kept across restarts. &ldquo;Quantity&rdquo; is what more or fewer items added at today&rsquo;s price; &ldquo;Price&rdquo; is the rest: market prices and the Divine rate moving.</div></div>
            <div class="shRange" id="shRange"><button data-d="1">1 day</button><button data-d="7" class="on">7 days</button><button data-d="30">30 days</button><button data-d="0">All</button></div>
            <div id="shEmpty" class="row" hidden><div class="rl hint-row">Not enough snapshots in this range yet: at least two are needed.</div></div>
            <div id="shBody">
              <div class="shHero"><span class="big" id="shDelta" data-noi18n-text>&mdash;</span><span class="sub" id="shSplit" data-noi18n-text></span></div>
              <div class="shWrap"><svg id="shChart" role="img" aria-label="Stash value over time"></svg><div class="shTip" id="shTip" data-noi18n-text></div></div>
              <h3 style="margin-top:18px">By category</h3>
              <table class="shTable" id="shGroups"></table>
              <h3 style="margin-top:18px">Biggest changes</h3>
              <table class="shTable" id="shItems"></table>
              <details style="margin-top:12px"><summary style="cursor:pointer;color:var(--ink-dim);font-size:11px">Data table</summary><table class="shTable" id="shPoints"></table></details>
            </div>
          </div>
        </div>
      </section>

      <section class="view" data-view="maps" hidden>
        <div class="panel-grid">
          <div class="card" style="grid-column:1/-1">
            <h3>This Map <span class="tag" id="mpNowName" data-noi18n-text></span></h3>
            <div class="row"><div class="rl hint-row" id="mpNone">Not in a map. Recording starts by itself when you enter one.</div></div>
            <div class="mpKpis" id="mpNow" hidden></div>
            <details id="mpNowMore" hidden style="margin-top:8px"><summary style="cursor:pointer;color:var(--ink-dim);font-size:11px">Bonuses and drops</summary><div id="mpNowBody" data-noi18n-text></div></details>
          </div>
          <div class="card" style="grid-column:1/-1">
            <h3>All Maps</h3>
            <div class="row"><div class="rl hint-row">Counts currency, runes, omens and everything else priced by name that drops near you, also what the loot filter hides or you don&rsquo;t pick up. Gear, waystones, tablets and items bought at a ritual altar are not counted. Prices are those of the moment the map was played.</div></div>
            <div class="mpKpis" id="mpAll"></div>
            <div class="row"><div class="rl">Measure drops by</div>
              <select class="numin" id="mpMetric" style="width:240px">
                <option value="value">Value per map (ex)</option><option value="perMin">Value per minute (ex)</option><option value="perKill">Value per 100 kills (ex)</option><option value="count">Items per map</option><option value="gold">Gold per map</option></select></div>
            <div class="row"><div class="rl">Only finished maps<small>leave out maps you left before the game called them complete</small></div>
              <input type="checkbox" id="mpDone"></div>
          </div>
          <div class="card" style="grid-column:1/-1">
            <h3>Bonus Against Drops</h3>
            <div class="row"><div class="rl">Bonus</div><select class="numin" id="mpX" data-noi18n-text style="width:420px"></select></div>
            <div id="mpEmpty" class="row"><div class="rl hint-row">No finished maps yet.</div></div>
            <div class="shWrap" id="mpPlot" hidden><svg id="mpChart" role="img" aria-label="Bonus against drops, one dot per map"></svg><div class="shTip" id="mpTip" data-noi18n-text></div></div>
            <div class="row"><div class="rl hint-row">The link runs from &minus;1 to +1: near +1, maps with more of the bonus dropped more; near 0, no visible link. It compares ranks, so one lucky drop can&rsquo;t decide it. It is not proof: bonuses often come together, and with few maps chance looks like a pattern.</div></div>
            <table class="shTable" id="mpRel"></table>
          </div>
          <div class="card" style="grid-column:1/-1">
            <h3>Recorded Maps</h3>
            <div id="mpRuns"></div>
          </div>
        </div>
      </section>

      <section class="view" data-view="value" hidden>
        <div class="panel-grid">
          <!-- Shared pricing config: applies to BOTH the ground overlay and the hover chip. -->
          <div class="card" style="grid-column:1/-1">
            <h3>General Pricing <span class="tag">&middot; poe.ninja</span></h3>
            <div class="row"><div class="rl hint-row" data-i18n="pricingIntro">These apply to <b>everything priced</b> below &mdash; ground loot, hover, monolith &amp; ritual rewards. Prices come from poe.ninja for the detected league.</div></div>
            <div class="row"><div class="rl">Price league<small>leave blank to auto-detect your league (HC/SC/Standard) from the game</small></div>
              <input class="numin" type="text" id="giLeague" data-gi="league" placeholder="auto-detect" style="width:200px"></div>
            <div class="row"><div class="rl">Thin market warning<small>fewer than N for sale or recently traded: add a &ldquo;?&rdquo; and don&rsquo;t highlight the price. 0 = never</small></div>
              <input class="numin" type="number" step="1" min="0" data-gi="minSupply"></div>
            <div class="row"><div class="rl hint-row">Pricing status: <span id="priceStatus" style="color:var(--ink-dim)">&mdash;</span></div></div>
          </div>

          <!-- Popular builds behind the "Worth keeping" verdict on magic/rare gear. -->
          <div class="card" style="grid-column:1/-1">
            <h3>Popular Builds <span class="tag">&middot; MetaBot.GG</span></h3>
            <div class="row"><div class="rl">What current builds want on gear<small>decides &ldquo;Worth keeping&rdquo; on magic and rare items you haven&rsquo;t price-checked</small></div>
              <button class="addbtn" id="bgUpdate" style="width:auto;margin:0;padding:9px 16px">Update builds</button></div>
            <div class="row"><div class="rl hint-row"><span id="bgState">&mdash;</span> <span id="bgWhen" data-noi18n-text></span></div></div>
            <div class="chips" id="bgList"></div>
            <div class="row"><div class="rl hint-row"><span>Build guides and ladder shares from</span> <a id="bgSource" href="https://metabot.gg/en/path-of-exile-2/builds" target="_blank" rel="noopener" style="color:var(--gold)">MetaBot.GG</a></div></div>
          </div>

          <!-- What the user's own Exiled-Exchange-2 checks say about mod combinations. -->
          <div class="card" style="grid-column:1/-1">
            <h3>Most Valuable Mod Combinations <span class="tag">&middot; from your price checks</span></h3>
            <div class="row"><div class="rl">Price checks expire after (days)<small>confidence is high for a day, medium for the next, then low until it expires</small></div>
              <input class="numin" type="number" step="1" min="1" max="90" id="ttlDays"></div>
            <div class="row"><div class="rl">Worth keeping from<small>magic and rare items priced below this are never marked worth keeping, whatever their mods</small></div>
              <span style="display:flex;gap:6px"><input class="numin" type="number" step="0.5" min="0.1" id="keepBar" style="width:80px">
              <select class="numin selin" id="keepUnit"><option value="chaos">Chaos</option><option value="ex">Exalted</option></select></span></div>
            <div class="row"><div class="rl hint-row"><span>Checked items in use:</span> <span id="lcItems" data-noi18n-text>0</span></div></div>
            <div id="lcList"></div>
            <div class="row"><div class="rl hint-row">A combination appears once 3 checked items of the same kind share it. Mods of the same tier count as equal.</div></div>
          </div>

          <!-- Ground loot value labels. -->
          <div class="card">
            <h3>Ground Loot</h3>
            <div class="row"><div class="rl">Show ground loot value<small>draw a value label over dropped items on the map</small></div>
              <label class="sw"><input type="checkbox" data-gi="enabled"><span class="track"></span><span class="knob"></span></label></div>
            <div class="row"><div class="rl hint-row">Show a label for these categories:</div></div>
            <div class="chips" id="giCats">
              <span class="chip" data-gicat="Uniques">Uniques</span>
              <span class="chip" data-gicat="Currency">Currency</span>
              <span class="chip" data-gicat="Forgemarks">Forgemarks</span>
              <span class="chip" data-gicat="Runes">Runes</span>
              <span class="chip" data-gicat="SoulCores">Soul Cores</span>
              <span class="chip" data-gicat="UncutGems">Uncut Gems</span>
              <span class="chip" data-gicat="Essences">Essences</span>
              <span class="chip" data-gicat="Fragments">Fragments</span>
              <span class="chip" data-gicat="Tablets">Tablets</span>
              <span class="chip" data-gicat="Delirium">Delirium</span>
              <span class="chip" data-gicat="Idols">Idols</span>
              <span class="chip" data-gicat="Abyss">Abyss</span>
              <span class="chip" data-gicat="Ritual">Ritual</span>
              <span class="chip" data-gicat="Breach">Breach</span>
              <span class="chip" data-gicat="Expedition">Expedition</span>
            </div>
            <div class="row"><div class="rl hint-row">Minimum value to show, per bucket (Ex) &mdash; drops below the floor are hidden:</div></div>
            <div class="row"><div class="rl">Uniques min<small>hide uniques under this (Ex)</small></div>
              <input class="numin" type="number" step="0.1" min="0" data-gi="uniqueMinEx"></div>
            <div class="row"><div class="rl">Currency min<small>hide currency under this (Ex)</small></div>
              <input class="numin" type="number" step="0.1" min="0" data-gi="currencyMinEx"></div>
            <div class="row"><div class="rl">Other min<small>runes / essences / fragments / … (Ex)</small></div>
              <input class="numin" type="number" step="0.1" min="0" data-gi="otherMinEx"></div>
            <div class="row"><div class="rl">Ritual altar min<small>hide prices under this in the ritual reward window (Ex), 0 = show all</small></div>
              <input class="numin" type="number" step="0.1" min="0" data-gi="ritualMinEx"></div>
            <div class="row"><div class="rl">Ritual altar jackpot<small>rewards worth at least this many Divine Orbs get a pulsing frame and a large chip, 0 = off</small></div>
              <input class="numin" type="number" step="0.1" min="0" data-gi="ritualJackpotMinDiv"></div>
            <div class="row"><div class="rl">Highlight threshold<small>border/emphasis at or above this value (Ex)</small></div>
              <input class="numin" type="number" step="1" min="0" data-gi="highlightMinEx"></div>
            <div class="row"><div class="rl">Currency-relative price colours<small>gray, green, yellow, cyan and magenta using Chaos and Divine exchange rates</small></div>
              <label class="sw"><input type="checkbox" data-gi="useCurrencyPriceTiers"><span class="track"></span><span class="knob"></span></label></div>
            <div class="row"><div class="rl hint-row">Unidentified uniques reveal their NAME + value; everything else (identified uniques, currency, runes, essences, …) shows the value only.</div></div>
          </div>

          <!-- Hover price chip (any item UI). -->
          <div class="card">
            <h3>Vendor &amp; stash highlights</h3>
            <div class="row"><div class="rl">Enable item highlights<small>show matching item borders in vendor and stash grids</small></div>
              <label class="sw"><input type="checkbox" data-ih="enabled"><span class="track"></span><span class="knob"></span></label></div>
            <div class="row"><div class="rl">Vendor</div><label class="sw"><input type="checkbox" data-ih="highlightNpc"><span class="track"></span><span class="knob"></span></label></div>
            <div class="row"><div class="rl">Stash</div><label class="sw"><input type="checkbox" data-ih="highlightStash"><span class="track"></span><span class="knob"></span></label></div>
            <div id="ihRules"></div>
            <button type="button" class="chip" id="ihAdd">+ Add highlight rule</button>
          </div>
          <div class="card">
            <h3>On Hover</h3>
            <div class="row"><div class="rl">Show item value on hover<small>a price chip beside the game tooltip in inventory / stash / vendor / reward UIs</small></div>
              <label class="sw"><input type="checkbox" data-hv="enabled"><span class="track"></span><span class="knob"></span></label></div>
            <div class="row"><div class="rl">Gear inspection<small>Show item level, sockets and rolled explicit mods on hover (experimental)</small></div>
              <label class="sw"><input type="checkbox" data-hv="showItemInspection"><span class="track"></span><span class="knob"></span></label></div>
            <div class="row"><div class="rl">Highlight threshold<small>emphasize the chip at or above this (stack) value (Ex)</small></div>
              <input class="numin" type="number" step="1" min="0" data-hv="highlightMinEx"></div>
            <div class="row"><div class="rl hint-row">Hovering is explicit intent, so this ignores the ground category toggles &amp; value floors &mdash; any priced item shows. Stacks show the per-unit price and the stack total.</div></div>
          </div>

          <div class="card">
            <h3>Stash &amp; Inventory Value</h3>
            <div class="row"><div class="rl">Enabled<small>estimate the value of visible stash items and backpack contents</small></div>
              <label class="sw"><input type="checkbox" data-sv="enabled"><span class="track"></span><span class="knob"></span></label></div>
            <div class="row"><div class="rl">Value on each item</div><label class="sw"><input type="checkbox" data-sv="showSlotLabels"><span class="track"></span><span class="knob"></span></label></div>
            <div class="row"><div class="rl">Totals and top items</div><label class="sw"><input type="checkbox" data-sv="showPanel"><span class="track"></span><span class="knob"></span></label></div>
            <div class="row"><div class="rl">Include inventory</div><label class="sw"><input type="checkbox" data-sv="includeInventory"><span class="track"></span><span class="knob"></span></label></div>
            <div class="row"><div class="rl">Minimum label value (Ex)</div><input class="numin" type="number" step="0.1" min="0" data-sv="minLabelEx"></div>
            <div class="row"><div class="rl">Highlight threshold (Ex)</div><input class="numin" type="number" step="1" min="0" data-sv="highlightMinEx"></div>
            <div class="row"><div class="rl">Top items</div><input class="numin" type="number" step="1" min="1" max="15" data-sv="topCount"></div>
            <div class="row"><div class="rl hint-row">Totals cover the visible items of the open tab. A partial read is marked in the panel. Click its title to collapse it.</div></div>
          </div>

          <!-- Monolith (expedition) reward overlay — a value/pricing feature, grouped here. -->
          <div class="card">
            <h3>Monolith Rewards <span class="tag">&middot; expedition</span></h3>
            <div class="row"><div class="rl">Enabled<small>Read and price runeshape rewards using the recovered 1.0 rune layout. Unknown anchors produce no predictions.</small></div>
              <label class="sw"><input type="checkbox" data-mono="enabled"><span class="track"></span><span class="knob"></span></label></div>
            <div class="row"><div class="rl">Min value to show / auto-path<small>hide the monolith entirely (icon, panel, auto-nav) below this (Ex). 0 = show every monolith</small></div>
              <input class="numin" type="number" step="1" min="0" data-mono="minValueEx"></div>
            <div class="row"><div class="rl">Highlight threshold<small>green value tier at or above this (Ex)</small></div>
              <input class="numin" type="number" step="1" min="0" data-mono="highlightMinEx"></div>
            <div class="row"><div class="rl">Hide collected<small>drop monoliths whose reward was already claimed</small></div>
              <label class="sw"><input type="checkbox" data-mono="hideCollected"><span class="track"></span><span class="knob"></span></label></div>
            <div class="row"><div class="rl">Show reward panel<small>the in-overlay nearby-monolith reward list</small></div>
              <label class="sw"><input type="checkbox" data-mono="showPanel"><span class="track"></span><span class="knob"></span></label></div>
            <div class="row"><div class="rl">Show map label<small>draw value + top reward at the icon</small></div>
              <label class="sw"><input type="checkbox" data-mono="showMapLabel"><span class="track"></span><span class="knob"></span></label></div>
          </div>

          <!-- Currency Exchange depth panel — value/pricing feature, grouped here. -->
          <div class="card">
            <h3>Currency Exchange <span class="tag">&middot; Kalguur market</span></h3>
            <div class="row"><div class="rl">Enabled<small>show the order-book depth panel when the exchange is open</small></div>
              <label class="sw"><input type="checkbox" data-ce="enabled"><span class="track"></span><span class="knob"></span></label></div>
            <div class="row"><div class="rl">Max rows<small>ladder rows to show per side</small></div>
              <input class="numin" type="number" step="1" min="1" max="64" data-ce="maxRows"></div>
            <div class="row"><div class="rl hint-row">The exchange guide shows I Want per I Have, available stock and an estimated fill for whole lots.</div></div>
          </div>
        </div>
        <div style="margin-top:18px; height:14px"><span class="saved" id="savedMsg2">&#10003; saved to config</span></div>
      </section>

    </main>
  </div>
</div>

<script>
const $ = s => document.querySelector(s);
const $$ = s => [...document.querySelectorAll(s)];

/* ── i18n: English is the source; for zh-TW the table from /api/i18n (Localization/zh-TW.json + atlas
   names) is applied to every text node / title / placeholder, including ones rendered later (a
   MutationObserver re-applies it). Paragraphs with markup are swapped whole via data-i18n keys. Values
   inside inputs (rule names, labels — user data) are never touched. ── */
let I18N={lang:'en',text:{},html:{},game:{},patterns:[]};
const _ws=s=>s.replace(/\s+/g,' ').trim();
function T(s){
  if(I18N.lang==='en'||s==null) return s;
  const str=String(s), k=_ws(str); if(!k) return str;
  let v=I18N.text[k]; if(v==null) v=I18N.game[k];
  if(v==null) for(const [rx,rep] of I18N.patterns){ if(rx.test(k)){ v=k.replace(rx,rep); break; } }
  if(v==null) return str;
  const lead=str.match(/^\s*/)[0], trail=str.match(/\s*$/)[0];
  return lead+v+trail;
}
function i18nNode(n){
  if(n.nodeType===3){
    const p=n.parentNode; if(!p||/^(SCRIPT|STYLE|TEXTAREA)$/.test(p.nodeName)||p.closest('[data-noi18n-text]')) return;
    const v=T(n.nodeValue); if(v!==n.nodeValue) n.nodeValue=v; return;
  }
  if(n.nodeType!==1||/^(SCRIPT|STYLE|TEXTAREA)$/.test(n.nodeName)) return;
  if(n.dataset&&n.dataset.i18n&&I18N.html[n.dataset.i18n]!=null){ if(!n._i18n){ n._i18n=1; n.innerHTML=I18N.html[n.dataset.i18n]; } return; }
  for(const a of ['title','placeholder']){ const o=n.getAttribute&&n.getAttribute(a); if(o){ const v=T(o); if(v!==o) n.setAttribute(a,v); } }
  for(const c of n.childNodes) i18nNode(c);
}
async function initI18n(){
  try{
    const r=await getJSON('/api/i18n');
    if(r&&r.lang&&r.lang!=='en'){
      I18N={lang:r.lang,text:{},html:(r.ui&&r.ui.html)||{},game:r.game||{},
            patterns:((r.ui&&r.ui.patterns)||[]).map(([p,x])=>[new RegExp(p),x])};
      for(const [k,v] of Object.entries((r.ui&&r.ui.text)||{})) I18N.text[_ws(k)]=v;
      document.documentElement.lang=r.lang;
      i18nNode(document.body);
      new MutationObserver(ms=>{ for(const m of ms){
        if(m.type==='characterData') i18nNode(m.target);
        else if(m.type==='attributes') i18nNode(m.target);
        else m.addedNodes.forEach(i18nNode);
      }}).observe(document.body,{subtree:true,childList:true,characterData:true,attributes:true,attributeFilter:['title','placeholder']});
    }
  }catch(e){}
}

let state=null, zone=null;
let activeTab='filters';
let atlasData=null, atlasView='region', atlasSel=new Set(), atlasHl=null, atlasNav=null, atlasArrow=null, atlasHlSelOnly=false, atlasGroup='all';

/* ── tabs ── */
$$('.tab').forEach(t=>t.onclick=()=>{
  activeTab=t.dataset.tab;
  $$('.tab').forEach(x=>x.classList.toggle('on',x===t));
  $$('.view').forEach(v=>v.hidden = v.dataset.view!==activeTab);
  if(activeTab==='settings') loadSettings();
  if(activeTab==='value'){ loadSettings(); pollPrices(); pollBuilds(); pollLearned(); }
  if(activeTab==='filters') loadFilters();
  if(activeTab==='landmarks') loadLandmarks();
  if(activeTab==='atlas'){ if(!atlasData) loadAtlas(); else renderAtlas(); }
  if(activeTab==='expedition') pollExpedition(true);
  if(activeTab==='stash'){ pollStash(); shKey=''; pollStashHistory(); }
  if(activeTab==='maps'){ mpKey=''; pollMaps(); }
});

/* ── polling (left rail vitals/zone/census) ── */
async function getJSON(u){ const r=await fetch(u,{cache:'no-store'}); if(!r.ok) throw 0; return r.json(); }
function setConn(live){ $('#conn').classList.toggle('live',live); $('#connTxt').textContent = T(live?'live':'offline'); }

async function tick(){
  try{
    state = await getJSON('/state');
    setConn(true);
    try{ zone = await getJSON('/api/zone'); }catch(e){ zone=null; }
    renderState();
    if(activeTab==='stash'){ pollStash(); if(Date.now()-shPolled>30000){ shPolled=Date.now(); pollStashHistory(); } }
    if(activeTab==='maps'&&Date.now()-mpPolled>3000) pollMaps();
    if(activeTab==='value'){ pollPrices(); pollLearned(); }   // keep the league/status live (prices load a few s after launch)
    if(activeTab==='expedition') pollExpedition(false);
    if(activeTab==='settings') pollAutoRadar();
  }catch(e){ setConn(false); }
}

/* ── settings tab (writes radar/visual + flask via the loopback-gated /api/settings) ── */
async function loadSettings(){
  try{
    const s = await getJSON('/api/settings');
    $$('[data-set]').forEach(el=>{
      const k=el.dataset.set;
      if(el.type==='checkbox') el.checked=!!s[k];
      else if(el.classList.contains('keyin')) el.value=vkToChar(s[k]);
      else if(s[k]!==undefined) el.value=s[k];
    });
    hpBars = s.hpBars || null;
    terrain = s.terrain || null;
    gi = s.groundItems || {};
    hover = s.hoverPrice || {};
    sv = s.stashValue || {};
    mono = s.monoliths || {};
    ce = s.currencyExchange || {};
    ih = s.itemHighlight || null;
    renderAutoRadar(s.autoRadar);
    renderHpBars(); renderTerrain(); renderGround(); renderHover(); renderStashValue(); renderMono(); renderExchange(); renderItemHighlights();
  }catch(e){}
}

let autoRadarSave=Promise.resolve(), autoRadarPending=0, autoRadarPollAt=0;
function pollAutoRadar(){
  if(autoRadarPending||Date.now()<autoRadarPollAt) return;
  autoRadarPollAt=Date.now()+2000;
  getJSON('/api/settings').then(s=>renderAutoRadar(s.autoRadar)).catch(()=>{});
}
function renderAutoRadar(settings){
  if(!settings||autoRadarPending) return;
  $$('[data-ar]').forEach(el=>{
    const key=el.dataset.ar;
    el.checked=!!settings[key];
    el.onchange=()=>{
      const value=el.checked;
      autoRadarPending++;
      autoRadarSave=autoRadarSave.then(()=>saveSetting('autoRadar',{[key]:value})).finally(()=>autoRadarPending--);
    };
  });
}

/* ── ground-item pricing (nested object: POST the whole {groundItems}) ── */
let gi = null;
function renderGround(){
  if(!gi) return;
  $$('[data-gi]').forEach(el=>{
    const k=el.dataset.gi;
    if(el.type==='checkbox') el.checked=!!gi[k];
    else if(gi[k]!==undefined && gi[k]!==null) el.value=gi[k];
  });
  const cats=new Set((gi.categories||[]).map(c=>(c||'').toLowerCase()));
  $$('#giCats .chip').forEach(c=>c.classList.toggle('on', cats.has(c.dataset.gicat.toLowerCase())));
}
function saveGround(){ if(gi) saveSetting('groundItems', gi); }
function wireGround(){
  $$('[data-gi]').forEach(el=>{
    const k=el.dataset.gi;
    if(el.type==='checkbox') el.onchange=()=>{ gi=gi||{}; gi[k]=el.checked; saveGround(); };
    else if(el.type==='text') el.onchange=()=>{ gi=gi||{}; gi[k]=el.value.trim(); saveGround(); };
    else el.onchange=()=>{ const v=parseFloat(el.value); if(!isNaN(v)){ gi=gi||{}; gi[k]=v; saveGround(); } };
  });
  $$('#giCats .chip').forEach(c=>c.onclick=()=>{
    c.classList.toggle('on');
    gi=gi||{};
    gi.categories=$$('#giCats .chip.on').map(x=>x.dataset.gicat);
    saveGround();
  });
}
/* ── hover price chip (nested object: POST the whole {hoverPrice}) ── */
let ih=null;
function saveItemHighlights(){ if(ih) saveSetting('itemHighlight',ih); }
function renderItemHighlights(){
  if(!ih) return;
  $$('[data-ih]').forEach(el=>{el.checked=!!ih[el.dataset.ih];el.onchange=()=>{ih[el.dataset.ih]=el.checked;saveItemHighlights();};});
  const list=$('#ihRules'); if(!list) return;
  list.innerHTML=(ih.rules||[]).map((r,i)=>`<div class="mechrow" data-i="${i}">
    <div class="top"><label class="sw"><input type="checkbox" data-ihr="enabled"${r.enabled?' checked':''}><span class="track"></span><span class="knob"></span></label>
      <input class="mname" data-ihr="name" value="${esc(r.name)}" aria-label="Rule name"><input type="color" data-ihr="color" value="${esc(r.color)}"><button type="button" class="chip ih-delete">×</button></div>
    <div class="row"><div class="rl">Panel / badge</div><select data-ihr="scope">${['Both','Npc','Stash'].map(s=>`<option${r.scope===s?' selected':''}>${s}</option>`).join('')}</select><input class="mname" data-ihr="badge" value="${esc(r.badge)}" aria-label="Badge"></div>
    <input class="matchin" data-ihr="itemTypes" value="${esc((r.itemTypes||[]).join(', '))}" placeholder="Item types, comma-separated (any if blank)">
    <input class="matchin" data-ihr="rarities" value="${esc((r.rarities||[]).join(', '))}" placeholder="Rarities (Normal, Magic, Rare, Unique)">
    <input class="matchin" data-ihr="modClauses" value="${esc((r.modClauses||[]).join(', '))}" placeholder="Mods: Life>=25+Resistance>=10, Spirit>=10">
    <div class="row"><div class="rl">Minimum sockets</div><input class="numin" type="number" min="0" max="6" data-ihr="minSockets" value="${r.minSockets||0}"></div>
    </div>`).join('');
  $$('#ihRules .mechrow').forEach(row=>{
    const r=ih.rules[+row.dataset.i];
    row.querySelectorAll('[data-ihr]').forEach(el=>el.onchange=()=>{
      const k=el.dataset.ihr;
      if(el.type==='checkbox') r[k]=el.checked;
      else if(el.type==='number') r[k]=Math.max(0,Math.min(6,parseInt(el.value,10)||0));
      else if(['itemTypes','rarities','modClauses'].includes(k)) r[k]=el.value.split(',').map(s=>s.trim()).filter(Boolean);
      else r[k]=el.value;
      saveItemHighlights();
    });
    row.querySelector('.ih-delete').onclick=()=>{ih.rules.splice(+row.dataset.i,1);renderItemHighlights();saveItemHighlights();};
  });
  $('#ihAdd').onclick=()=>{
    ih.rules=ih.rules||[]; if(ih.rules.length>=32) return;
    ih.rules.push({id:'rule-'+Date.now(),name:'New rule',badge:'Item',scope:'Both',enabled:true,color:'#ffd926',itemTypes:[],rarities:[],modClauses:[],minSockets:0});
    renderItemHighlights();saveItemHighlights();
  };
}
let hover = null;
function renderHover(){
  if(!hover) return;
  $$('[data-hv]').forEach(el=>{
    const k=el.dataset.hv;
    if(el.type==='checkbox') el.checked=!!hover[k];
    else if(hover[k]!==undefined && hover[k]!==null) el.value=hover[k];
  });
}
function saveHover(){ if(hover) saveSetting('hoverPrice', hover); }
function wireHover(){
  $$('[data-hv]').forEach(el=>{
    const k=el.dataset.hv;
    if(el.type==='checkbox') el.onchange=()=>{ hover=hover||{}; hover[k]=el.checked; saveHover(); };
    else el.onchange=()=>{ const v=parseFloat(el.value); if(!isNaN(v)){ hover=hover||{}; hover[k]=v; saveHover(); } };
  });
}
let sv = null;
function renderStashValue(){
  if(!sv) return;
  $$('[data-sv]').forEach(el=>{
    const key=el.dataset.sv;
    if(el.type==='checkbox') el.checked=!!sv[key];
    else if(sv[key]!==undefined) el.value=sv[key];
  });
}
function wireStashValue(){
  $$('[data-sv]').forEach(el=>el.addEventListener('change',()=>{
    if(!sv)return;
    const value=el.type==='checkbox'?el.checked:Number(el.value);
    if(el.type!=='checkbox'&&!Number.isFinite(value))return;
    sv[el.dataset.sv]=value;
    saveSetting('stashValue',sv);
  }));
}
/* ── live pricing status: shows the resolved league + load state, and uses the detected league as the
      placeholder in the (blank = auto-detect) league field so the user can see what auto-detect picked. ── */
/* Same units as the overlay: Divine from one up, Chaos below; Exalted until the rates are known. */
let rates={exPerDivine:0,exPerChaos:0};
function fmtPrice(ex){
  if(rates.exPerDivine>1 && ex>=rates.exPerDivine) return +(ex/rates.exPerDivine).toFixed(2)+' div';
  if(rates.exPerChaos>1){ const c=ex/rates.exPerChaos; if(c>=0.005) return (c>=10?Math.round(c):+c.toFixed(c>=1?1:2))+' c'; }
  return +ex.toFixed(2)+' ex';
}
async function pollPrices(){
  try{
    const p = await getJSON('/api/prices');
    rates={exPerDivine:p.exPerDivine||0, exPerChaos:p.exPerChaos||0};
    const st = $('#priceStatus'); const lg = $('#giLeague');
    if(lg && p.league) lg.placeholder = p.league + ' (auto)';
    if(st){
      st.textContent = p.loaded
        ? `${p.league||'?'} — ${p.count||0} items loaded`
        : (p.status||'loading…');
      st.style.color = p.loaded ? 'var(--good, #3ddc97)' : 'var(--ink-dim)';
    }
  }catch(e){}
}
/* ── popular builds: status, update button, and a link to each source guide (required attribution) ── */
let bgTimer=null, bgKey='';
function renderBuilds(b){
  const btn=$('#bgUpdate'), st=$('#bgState'), wh=$('#bgWhen'), list=$('#bgList'); if(!btn) return;
  btn.disabled=b.busy;
  st.textContent = b.busy ? 'Updating…' : b.error ? b.error : b.fetchedUtc ? 'Updated' : 'Using the builds that came with this version (2026-12-14)';
  st.style.color = b.error ? 'var(--blood-bright)' : '';
  wh.textContent = b.busy ? (b.total ? `${b.done}/${b.total}` : '') : b.fetchedUtc ? new Date(b.fetchedUtc).toLocaleString() : '';
  const key=JSON.stringify(b.guides); if(key!==bgKey){
    bgKey=key; list.textContent='';
    for(const g of b.guides){
      if(!/^https:\/\/metabot\.gg\//.test(g.url)) continue;
      const a=document.createElement('a'); a.className='chip on'; a.href=g.url; a.target='_blank'; a.rel='noopener'; a.style.textDecoration='none';
      const n=document.createElement('span'); n.textContent=g.name; a.append(n);
      if(g.share!=null) a.append(` ${g.share}%`);
      list.append(a);
    }
  }
  clearTimeout(bgTimer); if(b.busy) bgTimer=setTimeout(pollBuilds,1000);
}
async function pollBuilds(){ try{ renderBuilds(await getJSON('/api/builds')); }catch(e){} }
$('#bgUpdate').onclick=async()=>{
  try{ const r=await fetch('/api/builds',{method:'POST'}); if(r.ok) renderBuilds(await r.json()); }catch(e){}
};
/* ── mod combinations learned from price checks ── */
$('#ttlDays').onchange=e=>{ const v=Math.round(parseFloat(e.target.value)); if(v>=1&&v<=90&&gi){ gi.rares=gi.rares||{}; gi.rares.priceTtlDays=v; saveGround(); } };
function saveKeepBar(){
  const v=parseFloat($('#keepBar').value); if(!(v>0)||!gi) return;
  gi.rares=gi.rares||{};
  if($('#keepUnit').value==='chaos'){ gi.rares.minKeepChaos=v; } else { gi.rares.minKeepChaos=0; gi.rares.minKeepEx=v; }
  saveGround();
}
$('#keepBar').onchange=saveKeepBar; $('#keepUnit').onchange=saveKeepBar;
let shDays=7, shKey='', shPolled=0, shPts=null;
window.addEventListener('resize',()=>{ if(shPts&&activeTab==='stash') drawStashChart(shPts); });
$$('#shRange button').forEach(b=>b.onclick=()=>{ shDays=+b.dataset.d; $$('#shRange button').forEach(x=>x.classList.toggle('on',x===b)); shKey=''; pollStashHistory(); });
const shFmt=(v,sign)=>{ const a=Math.abs(v), s=a>=100?a.toFixed(0):a>=10?a.toFixed(1):a.toFixed(2); return (sign?(v>0.0049?'+':v<-0.0049?'−':''):(v<0?'−':''))+s+' div'; };
const shTime=t=>{ const d=new Date(t); return (d.getMonth()+1)+'/'+d.getDate()+' '+String(d.getHours()).padStart(2,'0')+':'+String(d.getMinutes()).padStart(2,'0'); };
async function pollStashHistory(){
  let h; try{ h=await getJSON('/api/stash/history?days='+shDays); }catch(e){ return; }
  const key=JSON.stringify(h); if(key===shKey) return; shKey=key;
  const empty=!h.change||h.points.length<2; $('#shEmpty').hidden=!empty; $('#shBody').hidden=empty;
  if(empty) return;
  const c=h.change, pct=c.fromDiv>0?c.deltaDiv/c.fromDiv*100:0;
  $('#shDelta').textContent=shFmt(c.deltaDiv,true)+'  ('+(pct>=0?'+':'−')+Math.abs(pct).toFixed(1)+'%)';
  $('#shSplit').textContent=shFmt(c.fromDiv)+' → '+shFmt(c.toDiv)+'  ·  '+T('Quantity')+' '+shFmt(c.qtyDiv,true)+'  ·  '+T('Price')+' '+shFmt(c.priceDiv,true);
  shPts=h.points; drawStashChart(h.points);
  const cell=(t,cls)=>{ const td=document.createElement('td'); td.textContent=t; if(cls) td.className=cls; return td; };
  const head=(cols)=>{ const tr=document.createElement('tr'); cols.forEach(x=>{ const th=document.createElement('th'); th.textContent=T(x); tr.append(th); }); return tr; };
  const g=$('#shGroups'); g.textContent=''; g.append(head(['Category','Start','Now','Change','Quantity','Price']));
  for(const r of c.groups){ const tr=document.createElement('tr'); tr.append(cell(r.group),cell(shFmt(r.fromDiv),'dim'),cell(shFmt(r.toDiv)),cell(shFmt(r.deltaDiv,true)),cell(shFmt(r.qtyDiv,true),'dim'),cell(shFmt(r.priceDiv,true),'dim')); g.append(tr); }
  const it=$('#shItems'); it.textContent=''; it.append(head(['Item','Held','Change','Quantity','Price']));
  for(const r of c.items){ const tr=document.createElement('tr'); tr.append(cell(r.name),cell(r.countFrom+' → '+r.countTo,'dim'),cell(shFmt(r.deltaDiv,true)),cell(shFmt(r.qtyDiv,true),'dim'),cell(shFmt(r.priceDiv,true),'dim')); it.append(tr); }
  const pt=$('#shPoints'); pt.textContent=''; pt.append(head(['Time','Total']));
  for(const p of h.points.slice().reverse()){ const tr=document.createElement('tr'); tr.append(cell(shTime(p.t)),cell(shFmt(p.div))); pt.append(tr); }
}
function drawStashChart(pts){
  const svg=$('#shChart'), W=svg.clientWidth||800, H=240, L=64, R=14, Tp=12, B=26, NS='http://www.w3.org/2000/svg';
  svg.setAttribute('viewBox',`0 0 ${W} ${H}`); svg.textContent='';
  const ts=pts.map(p=>+new Date(p.t)), vs=pts.map(p=>p.div);
  const t0=ts[0], t1=ts[ts.length-1]||t0+1, vmax0=Math.max(...vs), vmin0=Math.min(...vs);
  // Nice y range from 0 when the values sit near it, else a padded band so changes stay visible.
  const pad=(vmax0-vmin0)*0.15||vmax0*0.05||1; let lo=vmin0-pad<vmax0*0.25?0:vmin0-pad, hi=vmax0+pad;
  const step=Math.pow(10,Math.floor(Math.log10((hi-lo)/4))); const nice=[1,2,2.5,5,10].map(m=>m*step).find(s=>(hi-lo)/s<=5)||step*10;
  lo=Math.floor(lo/nice)*nice; hi=Math.ceil(hi/nice)*nice;
  const x=t=>L+(t1===t0?0.5:(t-t0)/(t1-t0))*(W-L-R), y=v=>Tp+(1-(v-lo)/(hi-lo))*(H-Tp-B);
  const el=(n,a)=>{ const e=document.createElementNS(NS,n); for(const k in a) e.setAttribute(k,a[k]); return e; };
  for(let v=lo; v<=hi+1e-9; v+=nice){
    svg.append(el('line',{x1:L,x2:W-R,y1:y(v),y2:y(v),stroke:'#271f14','stroke-width':1}));
    const tx=el('text',{x:L-8,y:y(v)+4,'text-anchor':'end',fill:'#6b5f49','font-size':10}); tx.textContent=(nice<1?v.toFixed(nice<0.1?2:1):v.toFixed(0)); svg.append(tx);
  }
  const ticks=Math.min(6,Math.max(2,Math.floor((W-L-R)/120)));
  for(let i=0;i<=ticks;i++){ const t=t0+(t1-t0)*i/ticks; const tx=el('text',{x:x(t),y:H-8,'text-anchor':i===0?'start':i===ticks?'end':'middle',fill:'#6b5f49','font-size':10}); tx.textContent=shTime(t); svg.append(tx); }
  const line=pts.map((p,i)=>(i?'L':'M')+x(ts[i]).toFixed(1)+','+y(p.div).toFixed(1)).join('');
  svg.append(el('path',{d:line+`L${x(t1).toFixed(1)},${y(lo)}L${x(t0).toFixed(1)},${y(lo)}Z`,fill:'rgba(200,160,73,0.14)'}));
  svg.append(el('path',{d:line,fill:'none',stroke:'#c8a049','stroke-width':2,'stroke-linejoin':'round','stroke-linecap':'round'}));
  const last=pts.length-1; svg.append(el('circle',{cx:x(ts[last]),cy:y(vs[last]),r:4,fill:'#ecca7e',stroke:'#15110b','stroke-width':2}));
  const cross=el('line',{y1:Tp,y2:H-B,stroke:'#9c8e72','stroke-width':1,'stroke-dasharray':'3 3',visibility:'hidden'}); svg.append(cross);
  const dot=el('circle',{r:4,fill:'#ecca7e',stroke:'#15110b','stroke-width':2,visibility:'hidden'}); svg.append(dot);
  const hit=el('rect',{x:L,y:Tp,width:W-L-R,height:H-Tp-B,fill:'transparent'}); svg.append(hit);
  const tip=$('#shTip');
  hit.onmousemove=ev=>{
    const r=svg.getBoundingClientRect(), mx=(ev.clientX-r.left)*W/r.width; const tm=t0+(mx-L)/(W-L-R)*(t1-t0);
    let k=0; for(let i=1;i<ts.length;i++) if(Math.abs(ts[i]-tm)<Math.abs(ts[k]-tm)) k=i;
    const px=x(ts[k]), py=y(vs[k]);
    cross.setAttribute('x1',px); cross.setAttribute('x2',px); cross.setAttribute('visibility','visible');
    dot.setAttribute('cx',px); dot.setAttribute('cy',py); dot.setAttribute('visibility','visible');
    const top=Object.entries(pts[k].groups).sort((a,b)=>b[1]-a[1]).slice(0,4);
    tip.innerHTML=''; const d=document.createElement('div'); d.className='tt'; d.textContent=shTime(ts[k]); tip.append(d);
    const v=document.createElement('div'); v.className='tv'; v.textContent=shFmt(vs[k]); tip.append(v);
    for(const [gname,gv] of top){ const l=document.createElement('div'); l.textContent=gname+'  '+shFmt(gv); tip.append(l); }
    tip.style.display='block';
    const sx=px*r.width/W, left=sx+14+tip.offsetWidth>r.width?sx-14-tip.offsetWidth:sx+14;
    tip.style.left=left+'px'; tip.style.top=Math.max(0,py*r.height/H-20)+'px';
  };
  hit.onmouseleave=()=>{ tip.style.display='none'; cross.setAttribute('visibility','hidden'); dot.setAttribute('visibility','hidden'); };
}
/* ── map statistics ── */
let mpData=null, mpKey='', mpPolled=0, mpX='@mapRarity', mpAllRel=null;
const MP_NAMES={'@playerRarity':'Your item rarity %','@mapRarity':'Map item rarity in total %','@packSize':'Pack size in total %','@level':'Area level'};
const mpName=f=>MP_NAMES[f]?T(MP_NAMES[f]):f;
const mpNum=v=>v==null?'—':Math.abs(v)>=1000?Math.round(v).toLocaleString('en-US'):String(+v.toFixed(Math.abs(v)>=100?0:Math.abs(v)>=10?1:2));
const mpEx=v=>v>0?mpNum(v)+' ex':'—';
const mpEl=(tag,txt,cls)=>{ const n=document.createElement(tag); if(txt!=null) n.textContent=txt; if(cls) n.className=cls; return n; };
$('#mpMetric').onchange=()=>{ mpKey=''; pollMaps(); }; $('#mpDone').onchange=()=>{ mpKey=''; pollMaps(); };
$('#mpX').onchange=()=>{ mpX=$('#mpX').value; if(mpData) drawMapChart(mpData.runs); };
window.addEventListener('resize',()=>{ if(mpData&&activeTab==='maps') drawMapChart(mpData.runs); });
function mpKpis(box,list){ box.textContent=''; for(const [label,val] of list){ const d=mpEl('div',null,'mpKpi'); d.append(mpEl('div',val,'v'),mpEl('div',T(label),'l')); d.firstChild.setAttribute('data-noi18n-text',''); box.append(d); } }
function mpDetail(box,r){
  box.textContent=''; const g=mpEl('div',null,'mpCols'), a=mpEl('div'), b=mpEl('table',null,'shTable');
  for(const m of r.mods) a.append(mpEl('div',m,'mpMod')); if(!r.mods.length) a.append(mpEl('div',T('No bonuses read'),'mpMod'));
  for(const d of r.drops){ const tr=mpEl('tr'); tr.append(mpEl('td',d.name),mpEl('td','×'+d.count,'dim'),mpEl('td',mpEx(d.ex))); b.append(tr); }
  g.append(a,b); box.append(g);
}
async function pollMaps(){
  mpPolled=Date.now();
  let d; try{ d=await getJSON('/api/maps?metric='+$('#mpMetric').value+($('#mpDone').checked?'&done=1':'')); }catch(e){ return; }
  const c=d.current; $('#mpNone').parentElement.hidden=!!c; $('#mpNow').hidden=!c; $('#mpNowMore').hidden=!c; $('#mpNowName').textContent=c?'· '+c.name+' · '+c.level:'';
  if(c){
    const f=c.factors, kills=c.kills.reduce((x,y)=>x+y,0);
    mpKpis($('#mpNow'),[['Drops so far',mpEx(c.valueEx)],['Your item rarity %',c.rarity==null?'—':mpNum(c.rarity)],['Map item rarity in total %',mpNum(f['@mapRarity'])],['Pack size in total %',mpNum(f['@packSize'])],['Kills',mpNum(kills)],['Gold',mpNum(c.gold)],['Minutes',mpNum(c.minutes)]]);
    if($('#mpNowMore').open) mpDetail($('#mpNowBody'),c);
  }
  const key=JSON.stringify([d.runs,d.relations]); if(key===mpKey) return; mpKey=key; mpData=d;
  const n=d.runs.length, sum=k=>d.runs.reduce((a,r)=>a+(+r[k]||0),0), mins=sum('minutes'), vals=d.runs.map(r=>r.valueEx).sort((a,b)=>a-b);
  const med=n?(vals[(n-1)>>1]+vals[n>>1])/2:null;
  mpKpis($('#mpAll'),[['Maps',String(n)],['Average per map (ex)',n?mpNum(sum('valueEx')/n):'—'],['Median per map (ex)',mpNum(med)],['Per hour (div)',mins>0?mpNum(sum('valueDiv')/mins*60):'—'],['Gold per map',n?mpNum(sum('gold')/n):'—'],['Minutes per map',n?mpNum(mins/n):'—']]);
  const sel=$('#mpX'); sel.textContent=''; for(const r of d.relations){ const o=mpEl('option',mpName(r.factor)); o.value=r.factor; sel.append(o); }
  if(!d.relations.some(r=>r.factor===mpX)&&d.relations.length) mpX=d.relations[0].factor; sel.value=mpX;
  drawMapChart(d.runs);
  const t=$('#mpRel'); t.textContent='';
  if(d.relations.length){
    const h=mpEl('tr'); ['Bonus','Range','Maps with it','Average with','Average without','Link',''].forEach(x=>h.append(mpEl('th',x?T(x):''))); t.append(h);
    for(const r of d.relations){
      const tr=mpEl('tr'), tag=['Too few maps','No visible link','Maybe','Strong link'][r.strength]; tr.style.cursor='pointer';
      const name=mpEl('td',mpName(r.factor)); name.setAttribute('data-noi18n-text','');
      tr.append(name,mpEl('td',r.min===r.max?mpNum(r.min):mpNum(r.min)+'–'+mpNum(r.max),'dim'),mpEl('td',String(r.with),'dim'),mpEl('td',mpNum(r.avgWith)),mpEl('td',mpNum(r.avgWithout),'dim'),
        mpEl('td',r.rho==null?'—':(r.rho>0?'+':r.rho<0?'−':'')+Math.abs(r.rho).toFixed(2)),mpEl('td',T(tag),r.strength>=2?'':'dim'));
      tr.onclick=()=>{ mpX=r.factor; sel.value=mpX; drawMapChart(d.runs); $('#mpPlot').scrollIntoView({block:'nearest'}); }; t.append(tr);
    }
  }
  const open=new Set([...$$('#mpRuns details[open]')].map(x=>x.dataset.id)), box=$('#mpRuns'); box.textContent='';
  for(const r of d.runs.slice().reverse()){
    const x=mpEl('details',null,'mpRun'); x.dataset.id=r.id; const s=mpEl('summary'); s.setAttribute('data-noi18n-text','');
    s.append(mpEl('span',shTime(r.start),'dim'),mpEl('span',r.name+' '+r.level+(r.complete?' ✓':''),'nm'),mpEl('span',T('Rarity')+' '+(r.rarity==null?'—':mpNum(r.rarity)+'%')+' + '+mpNum(r.factors['@mapRarity'])+'%','dim'),mpEl('span',mpNum(r.minutes)+' min','dim'),mpEl('span',mpEx(r.valueEx),'val'));
    const body=mpEl('div'); body.setAttribute('data-noi18n-text',''); x.append(s,body);
    const fill=()=>{ mpDetail(body,r); const del=mpEl('button',T('Delete this map'),'addbtn'); del.style.cssText='width:auto;margin:8px 0;padding:6px 14px';
      del.onclick=async()=>{ if(!confirm(T('Delete this map from the statistics?'))) return; try{ await fetch('/api/maps?delete='+encodeURIComponent(r.id),{method:'POST'}); }catch(e){} mpKey=''; pollMaps(); }; body.append(del); };
    x.ontoggle=()=>{ if(x.open&&!body.firstChild) fill(); }; if(open.has(r.id)){ x.open=true; fill(); } box.append(x);
  }
}
function drawMapChart(runs){
  const pts=runs.filter(r=>r.y!=null&&r.mods.length&&(mpX!=='@playerRarity'||r.factors[mpX]!=null)).map(r=>({x:r.factors[mpX]||0,y:r.y,r}));
  $('#mpEmpty').hidden=pts.length>0; $('#mpPlot').hidden=!pts.length; if(!pts.length) return;
  const svg=$('#mpChart'), W=svg.clientWidth||800, H=240, L=64, R=18, Tp=22, B=28, NS='http://www.w3.org/2000/svg';
  svg.setAttribute('viewBox',`0 0 ${W} ${H}`); svg.textContent='';
  const el=(n,a,t)=>{ const e=document.createElementNS(NS,n); for(const k in a) e.setAttribute(k,a[k]); if(t!=null) e.textContent=t; return e; };
  const scale=(lo,hi,n)=>{ if(hi===lo){ hi+=1; lo=lo>=1?lo-1:0; } const st=Math.pow(10,Math.floor(Math.log10((hi-lo)/n))); const s=[1,2,2.5,5,10].map(m=>m*st).find(v=>(hi-lo)/v<=n)||st*10; return [Math.floor(lo/s)*s,Math.ceil(hi/s)*s,s]; };
  const [y0,y1,ys]=scale(0,Math.max(...pts.map(p=>p.y)),4), [x0,x1,xs]=scale(Math.min(...pts.map(p=>p.x)),Math.max(...pts.map(p=>p.x)),7);
  const X=v=>L+(v-x0)/(x1-x0)*(W-L-R), Y=v=>Tp+(1-(v-y0)/(y1-y0))*(H-Tp-B);
  for(let v=y0;v<=y1+1e-9;v+=ys){ svg.append(el('line',{x1:L,x2:W-R,y1:Y(v),y2:Y(v),stroke:'#271f14','stroke-width':1}),el('text',{x:L-8,y:Y(v)+4,'text-anchor':'end',fill:'#9c8e72','font-size':10},mpNum(v))); }
  for(let v=x0;v<=x1+1e-9;v+=xs) svg.append(el('text',{x:X(v),y:H-8,'text-anchor':'middle',fill:'#9c8e72','font-size':10},mpNum(+v.toFixed(6))));
  svg.append(el('text',{x:4,y:12,fill:'#9c8e72','font-size':10},$('#mpMetric').selectedOptions[0].textContent));
  const tip=$('#mpTip'); tip.style.display='none';
  for(const p of pts){
    const c=el('circle',{cx:X(p.x),cy:Y(p.y),r:5,fill:'#c8a049',stroke:'#15110b','stroke-width':2}), h=el('circle',{cx:X(p.x),cy:Y(p.y),r:13,fill:'transparent'});
    svg.append(c); h.onmouseenter=()=>{ c.setAttribute('fill','#ecca7e'); c.setAttribute('r',6); tip.textContent='';
      tip.append(mpEl('div',p.r.name+' · '+shTime(p.r.start),'tt'),mpEl('div',mpNum(p.y),'tv'),mpEl('div',mpName(mpX)+': '+mpNum(p.x)));
      for(const d of p.r.drops.slice(0,3)) tip.append(mpEl('div',d.name+' ×'+d.count+(d.ex>0?'  '+mpEx(d.ex):'')));
      tip.style.display='block'; const b=svg.getBoundingClientRect(), sx=X(p.x)*b.width/W; tip.style.left=(sx+14+tip.offsetWidth>b.width?sx-14-tip.offsetWidth:sx+14)+'px'; tip.style.top=Math.max(0,Y(p.y)*b.height/H-20)+'px'; };
    h.onmouseleave=()=>{ c.setAttribute('fill','#c8a049'); c.setAttribute('r',5); tip.style.display='none'; }; p.h=h;
  }
  for(const p of pts) svg.append(p.h);
}
let stKey='';
async function stashAct(a){ try{ await fetch('/api/stash?action='+a,{method:'POST'}); }catch(e){} pollStash(); }
$('#stClear').onclick=()=>stashAct('clear');
async function pollStash(){
  try{
    const s=await getJSON('/api/stash');
    $('#stTabs').textContent=s.specialTabs; $('#stNormal').textContent=s.normalTabs; $('#stUnpriced').textContent=s.unpriced;
    $('#stTotal').textContent=s.loaded?s.total:'—';
    const key=JSON.stringify(s.groups); if(key===stKey) return; stKey=key;
    const open=new Set([...$$('#stList details[open]')].map(d=>d.dataset.g));
    const box=$('#stList'); box.textContent='';
    const el=(tag,txt,css)=>{ const n=document.createElement(tag); n.textContent=txt; if(css) n.style.cssText=css; return n; };
    for(const g of s.groups){
      const d=document.createElement('details'); d.style.cssText='margin:8px 0'; d.dataset.g=g.group; d.open=open.has(g.group);
      const sum=document.createElement('summary'); sum.style.cssText='cursor:pointer;display:flex;gap:12px';
      sum.append(el('span',g.group,'flex:1;color:var(--gold)'),el('span',g.total,'color:var(--gold-bright)'),el('span',Math.round(g.share*100)+'%','color:var(--ink-dim);width:44px;text-align:right'));
      d.append(sum);
      for(const it of g.items){
        const row=el('div','','display:flex;gap:12px;padding:2px 0 2px 16px');
        row.append(el('span',it.name,'flex:1'),el('span','×'+it.count,'color:var(--ink-dim);width:70px;text-align:right'),
                   el('span',it.unit,'color:var(--ink-dim);width:90px;text-align:right'),el('span',it.total,'width:90px;text-align:right'));
        d.append(row);
      }
      box.append(d);
    }
  }catch(e){}
}
let lcKey='';
async function pollLearned(){
  try{
    const l=await getJSON('/api/learned'); const t=$('#ttlDays');
    if(gi&&gi.rares&&document.activeElement!==t) t.value=gi.rares.priceTtlDays;
    const kb=$('#keepBar'), ku=$('#keepUnit');
    if(gi&&gi.rares&&document.activeElement!==kb&&document.activeElement!==ku){
      const c=gi.rares.minKeepChaos>0; ku.value=c?'chaos':'ex'; kb.value=c?gi.rares.minKeepChaos:gi.rares.minKeepEx;
    }
    $('#lcItems').textContent=l.items;
    const key=JSON.stringify(l.slots); if(key===lcKey) return; lcKey=key;
    const box=$('#lcList'); box.textContent='';
    const el=(tag,txt,css)=>{ const n=document.createElement(tag); n.textContent=txt; if(css) n.style.cssText=css; return n; };
    for(const s of l.slots){
      box.append(el('div',s.slot.replace(/([a-z])([A-Z])/g,'$1 $2'),'margin:10px 0 2px;color:var(--gold)'));
      for(const c of s.combos){
        const row=el('div','','display:flex;gap:12px;padding:3px 0;flex-wrap:wrap');
        row.append(el('span',`${c.mods}  (${c.tiers})`,'flex:1;min-width:220px'),el('span','~'+c.price,'color:var(--gold-bright)'),
                   el('span',`${c.low} – ${c.high} · ×${c.count}`,'color:var(--ink-dim)'),el('span',c.confidence,'color:var(--ink-dim)'));
        box.append(row);
      }
    }
  }catch(e){}
}
/* ── monolith (expedition) rewards (nested object: POST the whole {monoliths}) ── */
let mono = null;
function renderMono(){
  if(!mono) return;
  $$('[data-mono]').forEach(el=>{
    const k=el.dataset.mono;
    if(el.type==='checkbox') el.checked=!!mono[k];
    else if(mono[k]!==undefined && mono[k]!==null) el.value=mono[k];
  });
}
function saveMono(){ if(mono) saveSetting('monoliths', mono); }
function wireMono(){
  $$('[data-mono]').forEach(el=>{
    const k=el.dataset.mono;
    if(el.type==='checkbox') el.onchange=()=>{ mono=mono||{}; mono[k]=el.checked; saveMono(); };
    else el.onchange=()=>{ const v=parseFloat(el.value); if(!isNaN(v)){ mono=mono||{}; mono[k]=v; saveMono(); } };
  });
}
/* ── currency exchange depth panel (nested object: POST the whole {currencyExchange}) ── */
let ce = null;
function renderExchange(){
  if(!ce) return;
  $$('[data-ce]').forEach(el=>{
    const k=el.dataset.ce;
    if(el.type==='checkbox') el.checked=!!ce[k];
    else if(ce[k]!==undefined && ce[k]!==null) el.value=ce[k];
  });
}
function saveExchange(){ if(ce) saveSetting('currencyExchange', ce); }
function wireExchange(){
  $$('[data-ce]').forEach(el=>{
    const k=el.dataset.ce;
    if(el.type==='checkbox') el.onchange=()=>{ ce=ce||{}; ce[k]=el.checked; saveExchange(); };
    else el.onchange=()=>{ const v=parseFloat(el.value); if(!isNaN(v)){ ce=ce||{}; ce[k]=v; saveExchange(); } };
  });
}
async function saveSetting(key,val){
  try{
    await fetch('/api/settings',{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify({[key]:val})});
    // Flash every on-page "saved" indicator (one per tab) — only the visible tab's is seen.
    $$('.saved').forEach(m=>{ m.classList.add('show'); clearTimeout(m._t); m._t=setTimeout(()=>m.classList.remove('show'),1100); });
  }catch(e){}
}
function wireSettings(){
  $$('[data-set]').forEach(el=>{
    const k=el.dataset.set;
    if(el.type==='checkbox') el.onchange=()=>saveSetting(k,el.checked);
    else if(el.classList.contains('keyin')) el.onchange=()=>{ const vk=charToVk(el.value); if(vk) saveSetting(k,vk); el.value=vkToChar(vk); };
    else if(el.tagName==='SELECT') el.onchange=()=>saveSetting(k,el.value); // string value (e.g. flask mode)
    else el.onchange=()=>{ const v=parseFloat(el.value); if(!isNaN(v)) saveSetting(k,v); };
  });
}
// Flask key inputs accept a single character ('1'-'9', letters) → Win32 VK (== ASCII of uppercase).
const charToVk = s => { const c=(s||'').trim().toUpperCase().charCodeAt(0); return isNaN(c)?0:c; };
const vkToChar = v => v ? String.fromCharCode(v) : '';

/* ── icon / HP-bar / mechanics editors (nested objects: POST the whole {styles}/{hpBars}) ── */
let styles=null, hpBars=null, terrain=null;
const ICON_KEYS=[
  ['monsterNormal','Monster · Normal'],['monsterMagic','Monster · Magic'],
  ['monsterRare','Monster · Rare'],['monsterUnique','Monster · Unique'],
  ['player','Player'],['npc','NPC'],['chestRare','Chest · Rare'],
  ['chestUnique','Chest · Unique'],['chestMagic','Chest · Magic'],['chestNormal','Chest · Normal'],['transition','Transition'],
  ['poi','Point of Interest'],['landmark','Landmark']];
const esc=s=>(s||'').replace(/&/g,'&amp;').replace(/</g,'&lt;').replace(/>/g,'&gt;').replace(/"/g,'&quot;');
const pct=o=>Math.round((o==null?1:o)*100);

/* ── SVG icon library (served by /api/icons): drives both the in-page previews and the picker grid. ── */
let ICONS=[]; const ICONMAP={};
async function loadIcons(){
  try{ ICONS=await getJSON('/api/icons')||[]; }catch(e){ ICONS=[]; }
  for(const k in ICONMAP) delete ICONMAP[k];
  ICONS.forEach(d=>ICONMAP[(d.name||'').toLowerCase()]=d);
}
const iconDef=name=>ICONMAP[(name||'').toLowerCase()]||null;
function iconSvg(name,color){
  const d=iconDef(name); if(!d) return '';
  const c=color||'currentColor';
  return `<svg viewBox="${d.viewBox}" preserveAspectRatio="xMidYMid meet">`
    + (d.paths||[]).map(p=>`<path d="${esc(p)}" fill="${c}"/>`).join('') + `</svg>`;
}
function pickerHtml(name,color){
  const d=iconDef(name), nm=d?d.name:(name||'Circle');
  return `<span class="iconpick" data-val="${esc(nm)}"><span class="ipreview" style="color:${color||'var(--ink)'}">`
    + iconSvg(nm,color) + `</span><span class="ipname">${esc(nm)}</span><span class="ipcar">▼</span></span>`;
}
function refreshPicker(pk,name,color){
  const d=iconDef(name), nm=d?d.name:(name||'Circle');
  pk.dataset.val=nm;
  const pv=pk.querySelector('.ipreview'); pv.style.color=color||'var(--ink)'; pv.innerHTML=iconSvg(nm,color);
  pk.querySelector('.ipname').textContent=nm;
}
let _iconPop=null;
function ensureIconPop(){
  if(_iconPop) return _iconPop;
  _iconPop=document.createElement('div'); _iconPop.id='iconPop'; document.body.appendChild(_iconPop);
  document.addEventListener('mousedown',e=>{
    if(_iconPop.classList.contains('open') && !_iconPop.contains(e.target) && !e.target.closest('.iconpick')) _iconPop.classList.remove('open');
  });
  return _iconPop;
}
function openIconPicker(anchor,current,cb){
  const pop=ensureIconPop();
  pop.innerHTML='<div class="ipop-grid">'+ICONS.map(d=>
    `<div class="ipop-cell${d.name.toLowerCase()===(current||'').toLowerCase()?' sel':''}" data-n="${esc(d.name)}" title="${esc(d.name)}">`
    + iconSvg(d.name) + `<span class="cn">${esc(d.name)}</span></div>`).join('')+'</div>';
  pop.querySelectorAll('.ipop-cell').forEach(c=>c.onclick=()=>{ pop.classList.remove('open'); cb(c.dataset.n); });
  pop.classList.add('open');
  const r=anchor.getBoundingClientRect(), pw=pop.offsetWidth, ph=pop.offsetHeight;
  let left=Math.min(r.left, innerWidth-8-pw), top=r.bottom+4;
  if(top+ph>innerHeight-8) top=Math.max(8, r.top-4-ph);
  pop.style.left=Math.max(8,left)+'px'; pop.style.top=top+'px';
}
const saveStyles=()=>{ if(styles) saveSetting('styles',styles); };
const saveHpBars=()=>{ if(hpBars) saveSetting('hpBars',hpBars); };

function renderHpBars(){
  if(!hpBars) return;
  $$('[data-hp]').forEach(el=>{ if(hpBars[el.dataset.hp]!==undefined) el.value=hpBars[el.dataset.hp]; });
  $$('[data-hpcolor]').forEach(el=>{ el.value=hpBars[el.dataset.hpcolor]||'#ffffff'; });
}
function wireHpBars(){
  $$('[data-hp]').forEach(el=>{ el.onchange=()=>{ const v=parseFloat(el.value); if(!isNaN(v)&&hpBars){ hpBars[el.dataset.hp]=v; saveHpBars(); } }; });
  $$('[data-hpcolor]').forEach(el=>{ el.onchange=()=>{ if(hpBars){ hpBars[el.dataset.hpcolor]=el.value; saveHpBars(); } }; });
}

/* ── terrain color/transparency (POSTs the whole {terrain} object; rebuilds the terrain bitmap) ── */
const saveTerrain=()=>{ if(terrain) saveSetting('terrain',terrain); };
function renderTerrain(){
  if(!terrain) return;
  $$('[data-tcolor]').forEach(el=>{ el.value=terrain[el.dataset.tcolor]||'#ffffff'; });
  $$('[data-topacity]').forEach(el=>{ el.value=Math.round((terrain[el.dataset.topacity]??1)*100); });
  $$('[data-topv]').forEach(el=>{ el.textContent=Math.round((terrain[el.dataset.topv]??1)*100)+'%'; });
}
function wireTerrain(){
  $$('[data-tcolor]').forEach(el=>{ el.onchange=()=>{ if(terrain){ terrain[el.dataset.tcolor]=el.value; saveTerrain(); } }; });
  $$('[data-topacity]').forEach(el=>{
    const k=el.dataset.topacity, v=$(`[data-topv="${k}"]`);
    el.oninput=()=>{ if(v) v.textContent=el.value+'%'; };
    el.onchange=()=>{ if(terrain){ terrain[k]=(+el.value)/100; saveTerrain(); } };
  });
}

function iconRow(key,label,o){
  return `<div class="stylerow" data-k="${key}">
    <label class="sw"><input type="checkbox" class="i-en"${o.enabled?' checked':''}><span class="track"></span><span class="knob"></span></label>
    <span class="nm">${label}</span>
    ${pickerHtml(o.shape,o.color)}
    <input type="color" class="i-color" value="${o.color||'#ffffff'}">
    <input type="range" class="op i-op" min="0" max="100" value="${pct(o.opacity)}">
    <span class="opv">${pct(o.opacity)}%</span>
    <input type="number" class="numin sz i-size" step="0.1" min="0.5" value="${o.size}">
  </div>`;
}
function renderIcons(){
  if(!styles){ $('#iconStyles').innerHTML=''; return; }
  $('#iconStyles').innerHTML=ICON_KEYS.map(([k,l])=>iconRow(k,l,styles[k]||{})).join('');
  $$('#iconStyles .stylerow').forEach(row=>{
    const o=styles[row.dataset.k]; if(!o) return;
    const pk=row.querySelector('.iconpick');
    row.querySelector('.i-en').onchange=e=>{ o.enabled=e.target.checked; saveStyles(); };
    pk.onclick=()=>openIconPicker(pk,o.shape,n=>{ o.shape=n; refreshPicker(pk,n,o.color); saveStyles(); });
    row.querySelector('.i-color').onchange=e=>{ o.color=e.target.value; refreshPicker(pk,o.shape,o.color); saveStyles(); };
    const op=row.querySelector('.i-op'), opv=row.querySelector('.opv');
    op.oninput=()=>{ opv.textContent=op.value+'%'; };
    op.onchange=()=>{ o.opacity=(+op.value)/100; saveStyles(); };
    row.querySelector('.i-size').onchange=e=>{ const v=parseFloat(e.target.value); if(!isNaN(v)){ o.size=v; saveStyles(); } };
  });
}

/* Entity categories a mechanic rule can be gated to (value = Poe2Live.EntityCategory name). Empty
   selection = applies to every category. Labels are friendlier than the raw enum names. */
const MECH_CATS=[['Monster','Monsters'],['Chest','Chests'],['Other','Misc / POI'],
  ['Object','Terrain'],['Npc','NPCs'],['Transition','Transitions']];
function mechRow(m,i){
  const cats=m.categories||[];
  return `<div class="mechrow" data-i="${i}">
    <div class="top">
      <label class="sw"><input type="checkbox" class="m-en"${m.enabled?' checked':''}><span class="track"></span><span class="knob"></span></label>
      <input class="mname" placeholder="Name (e.g. Expedition)" value="${esc(m.name)}">
      <button class="delbtn m-del">Remove</button>
    </div>
    <input class="matchin m-match" placeholder="match terms, comma-separated (e.g. Strongbox, StrongBoxes)" value="${esc((m.match||[]).join(', '))}">
    <div class="mcats"><span class="mcats-lbl">Applies to</span>${MECH_CATS.map(([v,l])=>
      `<label class="catchip${cats.includes(v)?' on':''}"><input type="checkbox" class="m-cat" data-cat="${v}"${cats.includes(v)?' checked':''}>${l}</label>`).join('')}
      <span class="mcats-hint">${cats.length?'':'all types'}</span></div>
    <div class="ctl">
      ${pickerHtml(m.shape,m.color)}
      <input type="color" class="m-color" value="${m.color||'#ffffff'}">
      <input type="range" class="op m-op" min="0" max="100" value="${pct(m.opacity)}">
      <span class="opv">${pct(m.opacity)}%</span>
      <input type="number" class="numin sz m-size" step="0.1" min="0.5" value="${m.size}">
    </div>
  </div>`;
}
function renderMechanics(){
  if(!styles){ $('#mechList').innerHTML=''; return; }
  styles.mechanics=styles.mechanics||[];
  $('#mechList').innerHTML=styles.mechanics.map((m,i)=>mechRow(m,i)).join('');
  $$('#mechList .mechrow').forEach(row=>{
    const m=styles.mechanics[+row.dataset.i]; if(!m) return;
    const pk=row.querySelector('.iconpick');
    row.querySelector('.m-en').onchange=e=>{ m.enabled=e.target.checked; saveStyles(); };
    row.querySelector('.mname').onchange=e=>{ m.name=e.target.value; saveStyles(); };
    row.querySelector('.m-match').onchange=e=>{ m.match=e.target.value.split(',').map(s=>s.trim()).filter(Boolean); saveStyles(); };
    row.querySelectorAll('.m-cat').forEach(cb=>{ cb.onchange=()=>{
      m.categories=[...row.querySelectorAll('.m-cat:checked')].map(c=>c.dataset.cat);
      cb.closest('.catchip').classList.toggle('on',cb.checked);
      const h=row.querySelector('.mcats-hint'); if(h) h.textContent=m.categories.length?'':'all types';
      saveStyles(); }; });
    pk.onclick=()=>openIconPicker(pk,m.shape,n=>{ m.shape=n; refreshPicker(pk,n,m.color); saveStyles(); });
    row.querySelector('.m-color').onchange=e=>{ m.color=e.target.value; refreshPicker(pk,m.shape,m.color); saveStyles(); };
    const op=row.querySelector('.m-op'), opv=row.querySelector('.opv');
    op.oninput=()=>{ opv.textContent=op.value+'%'; };
    op.onchange=()=>{ m.opacity=(+op.value)/100; saveStyles(); };
    row.querySelector('.m-size').onchange=e=>{ const v=parseFloat(e.target.value); if(!isNaN(v)){ m.size=v; saveStyles(); } };
    row.querySelector('.m-del').onclick=()=>{ styles.mechanics.splice(+row.dataset.i,1); renderMechanics(); saveStyles(); };
  });
}
/* ── Rules tab: unified Display Rules + Hidden cull patterns ── */
let hidden=[], drules=[];
function flashF(){ const m=$('#savedMsgF'); if(!m) return; m.classList.add('show'); clearTimeout(m._t); m._t=setTimeout(()=>m.classList.remove('show'),1100); }
async function postHidden(body){ try{ await fetch('/api/hidden',{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify(body)}); flashF(); }catch(e){} }
async function loadFilters(){
  await loadModVocab();   // populate the mods autocomplete BEFORE rendering rule rows reference it
  await loadDrules();
  try{ const h=await getJSON('/api/hidden'); hidden=h.patterns||[]; }catch(e){ hidden=[]; }
  renderHidden();
}
/* The persistent monster-mod catalog feeds the <datalist> the Mods matcher autocompletes against, so
   you can pick a known aura/buff id instead of recalling it. Refreshed each time the Rules tab loads. */
let modLabelMap=new Map();
async function loadModVocab(){
  let entries=[];
  try{
    const r=await getJSON('/api/mods');
    entries=r.entries||((r.mods||[]).map(id=>({id,label:id})));
  }catch(_){}
  let dl=document.getElementById('modVocab');
  if(!dl){ dl=document.createElement('datalist'); dl.id='modVocab'; document.body.appendChild(dl); }
  dl.replaceChildren(...entries.map(m=>new Option(m.label,m.id)));
  modLabelMap=new Map(entries.map(m=>[m.id.toLowerCase(),m.label]));
}
function modLabel(term){ return modLabelMap.get(term.toLowerCase())||term; }
// Return null for a malformed saved expression. Its raw editor remains available and other edits
// leave the expression intact, preserving the matcher's fail-closed semantics.
function parseModGroups(mods){
  const clauses=(mods||[]).filter(s=>s!=='');
  if(clauses.some(s=>typeof s!=='string')) return null;
  const groups=clauses.map(s=>s.split('+').map(t=>t.trim()));
  return groups.some(g=>g.some(t=>!t))?null:groups;
}
function modRuleSummary(mods){
  const groups=parseModGroups(mods);
  return groups?groups.map(g=>g.map(modLabel).join(' AND ')).join(' OR '):(mods||[]).join(', ');
}
function modBuilderHtml(r){
  const groups=parseModGroups(r.mods);
  if(!groups) return '<div class="hint-row">Correct the raw mod expression to edit its groups.</div>';
  const active=Math.max(0,Math.min(r._modGroup??groups.length-1,groups.length-1));
  const chips=groups.map((g,gi)=>(gi?' <b>OR</b> ':'')+`<div class="modgroup${gi===active?' active':''}" data-group="${gi}" title="Select this alternative">${g.map((t,ti)=>`<span class="modterm" title="${esc(t)}">${esc(modLabel(t))}<button type="button" class="mod-remove" data-group="${gi}" data-term="${ti}" title="Remove ${esc(t)}">×</button></span>`).join(' <b>AND</b> ')}</div>`).join('');
  return `<div class="modgroups">${chips||'<span class="hint-row">Any monster mods</span>'}</div>
    <div class="modedit"><input class="matchin mod-pick" list="modVocab" placeholder="Search mod name, ID or enter a glob" autocomplete="off">
      <button type="button" class="chip mod-and">Add AND</button><button type="button" class="chip mod-or">Add OR</button></div>`;
}
function wireModBuilder(row,r,save){
  const picker=row.querySelector('.mod-pick');
  if(!picker) return;
  const commit=groups=>{ r.mods=groups.filter(g=>g.length).map(g=>g.join(' + ')); renderDrules(); save(); };
  const add=alternative=>{
    const term=picker.value.trim();
    if(!term||/[+,]/.test(term)) return;
    const groups=parseModGroups(r.mods)||[];
    const gi=alternative||!groups.length?groups.length:Math.max(0,Math.min(r._modGroup??groups.length-1,groups.length-1));
    if(gi===groups.length) groups.push([]);
    if(!groups[gi].some(t=>t.toLowerCase()===term.toLowerCase())) groups[gi].push(term);
    r._modGroup=gi; commit(groups);
  };
  row.querySelector('.mod-and').onclick=()=>add(false);
  row.querySelector('.mod-or').onclick=()=>add(true);
  picker.onkeydown=e=>{ if(e.key==='Enter'){e.preventDefault();add(false);} };
  row.querySelectorAll('.modgroup').forEach(g=>g.onclick=()=>{r._modGroup=+g.dataset.group;renderDrules();});
  row.querySelectorAll('.mod-remove').forEach(b=>b.onclick=e=>{
    e.stopPropagation(); const groups=parseModGroups(r.mods); if(!groups) return;
    const gi=+b.dataset.group; groups[gi].splice(+b.dataset.term,1);
    if(!groups[gi].length) groups.splice(gi,1);
    r._modGroup=Math.max(0,Math.min(gi,groups.length-1)); commit(groups);
  });
}

/* ── Display Rules: the unified ordered ruleset. The page holds the array, edits it, and re-POSTs
   the WHOLE list on any change (add / remove / reorder / toggle / field) — same pattern styles used. ── */
const DR_CATS=['Monster','Chest','Npc','Object','Other','Transition','Player','Tile'];
const DR_SELECTS=[['rarity','Rarity',['Normal','Magic','Rare','Unique']],['reaction','Reaction',['Hostile','Friendly']],
  ['life','Life',['Alive','Dead']],['chest','Chest',['Opened','Unopened']],['poi','POI',['Yes','No']],['encounter','Encounter',['Active','Complete']]];
let drSave=Promise.resolve();
async function saveDrules(){
  const body=JSON.stringify({rules:drules});
  drSave=drSave.catch(()=>{}).then(()=>fetch('/api/display-rules',{method:'POST',headers:{'Content-Type':'application/json'},body}));
  try{await drSave;flashF();}catch(e){}
}
async function loadDrules(){ try{ const r=await getJSON('/api/display-rules'); drules=r.rules||[]; }catch(e){ drules=[]; } renderDrules(); }
function drSel(f,l,o,cur){ return `<label class="drsel">${l}<select class="dr-cond" data-f="${f}"><option value=""${!cur?' selected':''}>any</option>`
  +o.map(x=>`<option value="${x}"${cur===x?' selected':''}>${x}</option>`).join('')+`</select></label>`; }
/* Concise matcher→action summary shown on the collapsed row so the list stays scannable. */
function drSummary(r){
  const p=[];
  p.push((r.categories&&r.categories.length)?r.categories.join('/'):'any type');
  if(r.match&&r.match.length) p.push('“'+r.match.join(', ')+'”');
  if(r.mods&&r.mods.length) p.push('mods: '+modRuleSummary(r.mods));
  ['rarity','reaction','life','chest','poi','encounter'].forEach(f=>{ if(r[f]) p.push(r[f]); });
  return esc(p.join(' · '));
}
function drRow(r,i){
  const open=!!r._open, cats=r.categories||[];
  const badges=(r.hide?'<span class="drbadge hide">hide</span>':'')
    +(r.navigable?'<span class="drbadge">path</span>':'');
  const body=open?`<div class="drbody">
      <div class="top"><input class="mname dr-name" value="${esc(r.name)}" placeholder="rule name"></div>
      <input class="matchin dr-match" placeholder="match: metadata terms, comma-separated (blank = any)" value="${esc((r.match||[]).join(', '))}">
      ${modBuilderHtml(r)}
      <input class="matchin dr-mods" aria-label="Raw monster mod expression" placeholder="Raw mods: Fire+Projectiles (AND), ManaSiphon (OR)" value="${esc((r.mods||[]).join(', '))}">
      <div class="mcats"><span class="mcats-lbl">Type</span>${DR_CATS.map(c=>
        `<label class="catchip${cats.includes(c)?' on':''}"><input type="checkbox" class="dr-cat" data-cat="${c}"${cats.includes(c)?' checked':''}>${c}</label>`).join('')}</div>
      <div class="drconds">${DR_SELECTS.map(([f,l,o])=>drSel(f,l,o,r[f])).join('')}</div>
      <div class="ctl">
        <label class="drflag dr-hideflag" title="hide matching entities entirely"><input type="checkbox" class="dr-hide"${r.hide?' checked':''}> Hide</label>
        ${pickerHtml(r.shape,r.color)}
        <input type="color" class="dr-color" value="${r.color||'#ffffff'}">
        <input type="range" class="op dr-op" min="0" max="100" value="${pct(r.opacity)}"><span class="opv">${pct(r.opacity)}%</span>
        <input type="number" class="numin sz dr-size" step="0.1" min="0.5" value="${r.size}">
        <input class="mname dr-label" style="flex:1;min-width:70px" value="${esc(r.label||'')}" placeholder="label (optional)">
        <label class="drflag" title="qualify as an auto-path navigation target"><input type="checkbox" class="dr-nav"${r.navigable?' checked':''}> Auto-path</label>
      </div>
    </div>`:'';
  return `<div class="mechrow drrow${r.hide?' hideon':''}${open?' open':''}${r.enabled?'':' off'}" data-i="${i}">
    <div class="drhead">
      <label class="sw" title="enabled"><input type="checkbox" class="dr-en"${r.enabled?' checked':''}><span class="track"></span><span class="knob"></span></label>
      <span class="drcaret">${open?'▾':'▸'}</span>
      <span class="drswatch" style="color:${r.color||'#fff'}">${r.hide?'':iconSvg(r.shape,r.color)}</span>
      <span class="drnm">${esc(r.name||'(unnamed)')}</span>
      <span class="drsum">${drSummary(r)}</span>
      <span class="drbadges">${badges}</span>
      <span class="drord"><button class="ordbtn dr-up" title="higher precedence">▲</button><button class="ordbtn dr-dn" title="lower precedence">▼</button></span>
      <button class="delbtn dr-del" title="remove">✕</button>
    </div>
    ${body}
  </div>`;
}
function renderDrules(){
  const host=$('#drList'); if(!host) return;
  host.innerHTML = drules.length ? drules.map(drRow).join('') : '<div class="row"><div class="rl hint-row">No display rules yet. Add one below.</div></div>';
  $$('#drList .drrow').forEach(row=>{
    const i=+row.dataset.i, r=drules[i]; if(!r) return;
    const save=saveDrules;
    // Header (always present): click anywhere except a control toggles expand.
    row.querySelector('.drhead').onclick=e=>{ if(e.target.closest('input,button,select,label,.drord')) return; r._open=!r._open; renderDrules(); };
    row.querySelector('.dr-en').onchange=e=>{ r.enabled=e.target.checked; row.classList.toggle('off',!r.enabled); save(); };
    row.querySelector('.dr-up').onclick=()=>{ if(i>0){ const t=drules[i-1]; drules[i-1]=drules[i]; drules[i]=t; renderDrules(); save(); } };
    row.querySelector('.dr-dn').onclick=()=>{ if(i<drules.length-1){ const t=drules[i+1]; drules[i+1]=drules[i]; drules[i]=t; renderDrules(); save(); } };
    row.querySelector('.dr-del').onclick=()=>{ drules.splice(i,1); renderDrules(); save(); };
    if(!r._open) return; // body controls only exist when expanded
    const pk=row.querySelector('.iconpick');
    row.querySelector('.dr-name').onchange=e=>{ r.name=e.target.value; save(); };
    row.querySelector('.dr-match').onchange=e=>{ r.match=e.target.value.split(',').map(s=>s.trim()).filter(Boolean); save(); };
    row.querySelector('.dr-mods').onchange=e=>{ r.mods=e.target.value.split(',').map(s=>s.trim()).filter(Boolean); delete r._modGroup; renderDrules(); save(); };
    wireModBuilder(row,r,save);
    row.querySelectorAll('.dr-cat').forEach(cb=>cb.onchange=()=>{ r.categories=[...row.querySelectorAll('.dr-cat:checked')].map(c=>c.dataset.cat); cb.closest('.catchip').classList.toggle('on',cb.checked); save(); });
    row.querySelectorAll('.dr-cond').forEach(sel=>sel.onchange=()=>{ r[sel.dataset.f]=sel.value||null; save(); });
    row.querySelector('.dr-hide').onchange=e=>{ r.hide=e.target.checked; row.classList.toggle('hideon',r.hide); save(); };
    pk.onclick=()=>openIconPicker(pk,r.shape,n=>{ r.shape=n; refreshPicker(pk,n,r.color); save(); });
    row.querySelector('.dr-color').onchange=e=>{ r.color=e.target.value; refreshPicker(pk,r.shape,r.color); save(); };
    const op=row.querySelector('.dr-op'),opv=row.querySelector('.opv'); op.oninput=()=>opv.textContent=op.value+'%'; op.onchange=()=>{ r.opacity=(+op.value)/100; save(); };
    row.querySelector('.dr-size').onchange=e=>{ const v=parseFloat(e.target.value); if(!isNaN(v)){ r.size=v; save(); } };
    row.querySelector('.dr-label').onchange=e=>{ r.label=e.target.value; save(); };
    row.querySelector('.dr-nav').onchange=e=>{ r.navigable=e.target.checked; save(); };
  });
}
$('#drAdd')?.addEventListener('click',()=>{ drules.push({enabled:true,name:'New rule',categories:[],match:[],shape:'Circle',color:'#ffd926',opacity:1,size:4,_open:true}); renderDrules(); saveDrules(); });

/* ── Add-rule picker: browse the area's live ENTITIES + terrain TILE names + monster MODS, filter,
   click to seed a rule (entity → entity rule by category; tile → Tile rule; mod → Monster rule whose
   Mods matcher targets that affix id). Removes the guesswork of typing metadata/mod ids. ── */
let _pickEl=null, _pickEnts=[], _pickTiles=[], _pickKind='all', _pickQ='';
const lastSeg=s=>((s||'').split('/').pop()||'').replace(/@\d+$/,'').replace(/\.tdt$/i,'');
function ensurePick(){
  if(_pickEl) return _pickEl;
  _pickEl=document.createElement('div'); _pickEl.id='pickPop';
  _pickEl.innerHTML=`<div class="pickbox">
    <div class="pickhead">
      <input id="pickSearch" type="search" placeholder="filter by name / metadata / tile path / mod id…">
      <span class="pickkinds"><button class="chip on" data-k="all">All</button><button class="chip" data-k="entity">Entities</button><button class="chip" data-k="tile">Tiles</button><button class="chip" data-k="mod">Mods</button></span>
      <button class="pickclose" title="close">✕</button>
    </div>
    <div class="picklist" id="pickList"></div>
    <div class="pickfoot">Click a target to add a rule for it (opens expanded to refine). Entities seed an entity rule; tiles seed a Tile rule; mods seed a Monster rule matching that affix.</div>
  </div>`;
  document.body.appendChild(_pickEl);
  _pickEl.querySelector('.pickclose').onclick=()=>_pickEl.classList.remove('open');
  _pickEl.onclick=e=>{ if(e.target===_pickEl) _pickEl.classList.remove('open'); };
  _pickEl.querySelector('#pickSearch').oninput=e=>{ _pickQ=e.target.value.toLowerCase(); renderPick(); };
  _pickEl.querySelectorAll('.pickkinds .chip').forEach(c=>c.onclick=()=>{ _pickKind=c.dataset.k; _pickEl.querySelectorAll('.pickkinds .chip').forEach(x=>x.classList.toggle('on',x===c)); renderPick(); });
  return _pickEl;
}
async function openPicker(){
  const pop=ensurePick(); pop.classList.add('open');
  _pickQ=''; _pickKind='all';
  pop.querySelector('#pickSearch').value=''; pop.querySelectorAll('.pickkinds .chip').forEach((x,j)=>x.classList.toggle('on',j===0));
  $('#pickList').innerHTML='<div class="pickempty">Loading…</div>';
  try{ _pickEnts=await getJSON('/entities?limit=1000')||[]; }catch(_){ _pickEnts=[]; }
  try{ const t=await getJSON('/api/tiles'); _pickTiles=(t&&t.tiles)||[]; }catch(_){ _pickTiles=[]; }
  renderPick(); pop.querySelector('#pickSearch').focus();
}
/* Aggregate the live entities' affix-mod ids into distinct rows: one per mod id, with a carrier
   count and a few example monster names — so you can see which auras/buffs are actually in the zone
   right now and pick one to track. (Each entity lists a mod id at most once, so count = #monsters.) */
function pickMods(){
  const map=new Map(); // modId -> {count, names:Set}
  _pickEnts.forEach(e=>{ (e.mods||[]).forEach(m=>{ if(!m)return; let v=map.get(m); if(!v){v={count:0,names:new Set()}; map.set(m,v);} v.count++; const nm=e.name||lastSeg(e.metadata); if(nm) v.names.add(nm); }); });
  return [...map.entries()].sort((a,b)=>b[1].count-a[1].count).map(([m,v])=>({
    kind:'mod', cat:'Mod', name:m, modId:m, count:v.count,
    sub:[...v.names].slice(0,4).join(', ')||'monster affix',
  }));
}
function pickItems(){
  const q=_pickQ, out=[];
  if(_pickKind==='all'||_pickKind==='entity'){
    const seen=new Set();
    _pickEnts.forEach(e=>{ const k=e.category+'|'+e.metadata; if(seen.has(k))return; seen.add(k);
      if(q && !((e.metadata||'').toLowerCase().includes(q)||(e.name||'').toLowerCase().includes(q)||(e.category||'').toLowerCase().includes(q)))return;
      out.push({kind:'entity',cat:e.category,name:e.name||lastSeg(e.metadata),sub:e.metadata,rarity:e.rarity}); });
  }
  if(_pickKind==='all'||_pickKind==='tile'){
    _pickTiles.forEach(p=>{ if(q && !p.toLowerCase().includes(q))return; out.push({kind:'tile',cat:'Tile',name:lastSeg(p),sub:p}); });
  }
  if(_pickKind==='all'||_pickKind==='mod'){
    pickMods().forEach(it=>{ if(q && !(it.name.toLowerCase().includes(q)||it.sub.toLowerCase().includes(q)))return; out.push(it); });
  }
  return out;
}
function renderPick(){
  const items=pickItems(), list=$('#pickList');
  list.innerHTML = items.length ? items.slice(0,600).map((it,i)=>
    `<div class="pickrow" data-i="${i}"><span class="pickbadge ${it.kind}">${it.kind==='tile'?'TILE':it.kind==='mod'?'MOD':esc(it.cat)}</span>`
    +`<span class="picknm">${esc(it.name)}</span><span class="picksub">${esc(it.sub)}</span>`
    +(it.kind==='mod'?`<span class="pickcount">×${it.count}</span>`:'')
    +(it.rarity&&it.rarity!=='NonMonster'?`<span class="pickrar">${esc(it.rarity)}</span>`:'')+`</div>`).join('')
    : `<div class="pickempty">No matches${(_pickEnts.length+_pickTiles.length===0)?' — are you in game?':''}.</div>`;
  $$('#pickList .pickrow').forEach(row=>row.onclick=()=>pickItem(items[+row.dataset.i]));
}
function pickItem(it){
  if(!it) return;
  let r;
  if(it.kind==='tile')
    r={enabled:true,name:it.name,categories:['Tile'],match:[lastSeg(it.sub)],shape:'Diamond',color:'#f259f2',opacity:1,size:5,navigable:true,_open:true};
  else if(it.kind==='mod')
    r={enabled:true,name:it.name,categories:['Monster'],match:[],mods:[it.modId],shape:'Star',color:'#26d9c0',opacity:1,size:6,_open:true};
  else
    r={enabled:true,name:it.name,categories:[it.cat],match:[lastSeg(it.sub)],shape:'Star',color:'#ffd926',opacity:1,size:6,_open:true};
  drules.unshift(r); renderDrules(); saveDrules();
  _pickEl.classList.remove('open');
  const first=$('#drList .drrow'); if(first) first.scrollIntoView({block:'center'});
}
$('#drPick')?.addEventListener('click',openPicker);
function renderHidden(){
  $('#hideList').innerHTML = hidden.length ? hidden.map(p=>
    `<span class="chip on" data-p="${esc(p)}">${esc(p)} <b style="margin-left:5px;cursor:pointer">&#10005;</b></span>`).join('')
    : '<span style="color:var(--ink-faint);font-size:11px;font-style:italic">Nothing hidden.</span>';
  $$('#hideList .chip').forEach(c=>c.querySelector('b').onclick=()=>{ postHidden({remove:c.dataset.p}).then(loadFilters); });
}
$('#hideAdd').onclick=()=>{
  const p=$('#hidePattern').value.trim(); if(!p) return;
  $('#hidePattern').value='';
  postHidden({add:p}).then(loadFilters);
};
$('#hidePattern').onkeydown=e=>{ if(e.key==='Enter') $('#hideAdd').click(); };

/* ── Landmarks tab: view/edit the curated map-label table (baked + user overlay) + import/export ── */
let lmEntries=[], lmAreaOnly=true, lmQ='';
function flashL(){ const m=$('#savedMsgL'); if(!m) return; m.classList.add('show'); clearTimeout(m._t); m._t=setTimeout(()=>m.classList.remove('show'),1100); }
async function loadLandmarks(){
  try{ const r=await getJSON('/api/landmarks'); lmEntries=r.entries||[]; }catch(e){ lmEntries=[]; }
  const a=$('#lmArea'); if(a && !a.value) a.value=(state&&state.areaCode)||'';
  renderLandmarks();
}
async function postLandmarks(body){
  try{ const r=await fetch('/api/landmarks',{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify(body)}); const j=await r.json(); if(j&&j.entries) lmEntries=j.entries; flashL(); }catch(e){}
  renderLandmarks();
}
function lmRow(e){
  const badge=e.suppressed?'hidden':e.source;
  const del=e.suppressed?'Restore':(e.source==='user'?'Remove':'Hide');
  return `<div class="lmrow${e.suppressed?' sup':''}" data-area="${esc(e.area)}" data-pat="${esc(e.pattern)}">
    <span class="lmbadge ${badge}">${badge}</span>
    <span class="lmarea">${esc(e.area)}</span>
    <input class="mname lmlabel" value="${esc(e.label||'')}" placeholder="${e.suppressed?'(hidden)':'label'}">
    <span class="lmpath" title="${esc(e.pattern)}">${esc(e.pattern)}</span>
    <button class="delbtn lm-del">${del}</button>
  </div>`;
}
function renderLandmarks(){
  const host=$('#lmList'); if(!host) return;
  const area=(state&&state.areaCode)||'';
  const rows=lmEntries.filter(e=>{
    if(lmAreaOnly && e.area!=='*' && e.area!==area) return false;
    if(lmQ){ if(!((e.area+' '+e.pattern+' '+(e.label||'')).toLowerCase().includes(lmQ))) return false; }
    return true;
  });
  host.innerHTML = rows.length ? rows.map(lmRow).join('')
    : `<div class="row"><div class="rl hint-row">No curated landmarks${lmAreaOnly?' for this area ('+esc(area||'—')+')':''}. Add one below${lmAreaOnly?', or turn off &ldquo;This area only&rdquo;':''}.</div></div>`;
  $$('#lmList .lmrow').forEach(row=>{
    const area=row.dataset.area, pat=row.dataset.pat, e=lmEntries.find(x=>x.area===area&&x.pattern===pat); if(!e) return;
    row.querySelector('.lmlabel').onchange=ev=>postLandmarks({set:{area,pattern:pat,label:ev.target.value}});
    row.querySelector('.lm-del').onclick=()=>{
      if(e.suppressed || e.source==='user') postLandmarks({remove:{area,pattern:pat}}); // restore baked / delete user
      else postLandmarks({set:{area,pattern:pat,label:null}});                          // suppress a baked entry
    };
  });
}
$('#lmSearch')?.addEventListener('input',e=>{ lmQ=e.target.value.toLowerCase(); renderLandmarks(); });
$('#lmAreaOnly')?.addEventListener('click',()=>{ lmAreaOnly=!lmAreaOnly; $('#lmAreaOnly').classList.toggle('on',lmAreaOnly); renderLandmarks(); });
$('#lmAdd')?.addEventListener('click',()=>{
  const area=($('#lmArea').value||'').trim(), pat=($('#lmPat').value||'').trim(), label=($('#lmLabel').value||'').trim();
  if(!area||!pat||!label) return;
  $('#lmPat').value=''; $('#lmLabel').value='';
  postLandmarks({set:{area,pattern:pat,label}});
});
$('#lmExport')?.addEventListener('click',async()=>{
  try{ const txt=await (await fetch('/api/landmarks?export=1',{cache:'no-store'})).text();
    const a=document.createElement('a'); a.href=URL.createObjectURL(new Blob([txt],{type:'application/json'}));
    a.download='CustomLandmarks.json'; a.click(); URL.revokeObjectURL(a.href);
  }catch(e){}
});
$('#lmImport')?.addEventListener('click',()=>{
  const inp=document.createElement('input'); inp.type='file'; inp.accept='.json,application/json';
  inp.onchange=()=>{ const f=inp.files&&inp.files[0]; if(!f) return; const rd=new FileReader();
    rd.onload=()=>{ try{ postLandmarks({import:JSON.parse(rd.result)}); }catch(_){ alert('Invalid JSON file'); } };
    rd.readAsText(f); };
  inp.click();
});

/* ── atlas tab (read-only inspection of the map-data we can read) ── */
let atlasOptsWired=false, atlasGroupsData=[];
async function wireAtlasOpts(){
  let s; try{ s=await getJSON('/api/settings'); }catch(e){ return; }
  document.querySelectorAll('#atlasOpts [data-atset]').forEach(el=>{
    const k=el.dataset.atset;
    if(el.type==='checkbox'){ el.checked=!!s[k]; el.onchange=()=>saveSetting(k,el.checked); }
    else { el.value=s[k]; el.onchange=()=>saveSetting(k, parseFloat(el.value)); }
  });
  atlasGroupsData = Array.isArray(s.atlasGroups) ? s.atlasGroups.map(g=>({name:g.name||'',color:g.color||'#E0B341',maps:(g.maps||[]).slice()})) : [];
  renderAtlasGroups();
}
function saveAtlasGroups(){ saveSetting('atlasGroups', atlasGroupsData); }
function renderAtlasGroups(){
  const box=document.querySelector('#atlasGroups'); if(!box) return;
  if(atlasGroupsData.length===0){ box.innerHTML='<span class="hint-row" style="opacity:.6">No groups. Maps in a group draw in its colour when tracked.</span>'; return; }
  box.innerHTML = atlasGroupsData.map((g,i)=>
    '<div style="display:grid;grid-template-columns:130px 44px 1fr 60px;gap:8px;align-items:start;padding:5px 0;border-bottom:1px solid var(--line)">'
    +'<input data-gi="'+i+'" data-gf="name" value="'+esc(g.name)+'" placeholder="group name" style="width:100%">'
    +'<input data-gi="'+i+'" data-gf="color" type="color" value="'+esc(g.color)+'" style="width:40px;height:28px;padding:0;border:none;background:none">'
    +'<textarea data-gi="'+i+'" data-gf="maps" rows="2" placeholder="one map name per line" style="width:100%;resize:vertical">'+esc((g.maps||[]).join('\n'))+'</textarea>'
    +'<button class="chip" data-gdel="'+i+'">Delete</button></div>'
  ).join('');
  box.querySelectorAll('[data-gf]').forEach(el=>{
    const i=+el.dataset.gi, f=el.dataset.gf;
    el.onchange=()=>{ if(f==='maps') atlasGroupsData[i].maps=el.value.split('\n').map(x=>x.trim()).filter(Boolean); else atlasGroupsData[i][f]=el.value; saveAtlasGroups(); };
  });
  box.querySelectorAll('[data-gdel]').forEach(b=>b.onclick=()=>{ atlasGroupsData.splice(+b.dataset.gdel,1); renderAtlasGroups(); saveAtlasGroups(); });
}
document.querySelector('#atlasGroupAdd')?.addEventListener('click',()=>{ atlasGroupsData.push({name:'New group',color:'#E0B341',maps:[]}); renderAtlasGroups(); saveAtlasGroups(); });
async function loadAtlas(){
  $('#atlasStatus').textContent='reading…';
  if(!atlasOptsWired){ atlasOptsWired=true; wireAtlasOpts(); }
  try{ atlasData=await getJSON('/api/atlas'); }catch(e){ atlasData={located:false,note:'request failed'}; }
  renderAtlas();
}
function renderAtlas(){
  const d=atlasData; if(!d){ return; }
  const st=$('#atlasStatus'); const nd=d.nodes;
  if(!(nd&&nd.total)) st.textContent = d.note || 'atlas closed — open it in-game + Refresh';
  else st.textContent = nd.total+' nodes · '+nd.hasContent+' with content · '
        +(d.allKinds?.length||0)+' kind / '+(d.allTags?.length||0)+' content / '+(d.allMaps?.length||0)+' map filters';
  // Seed active rules from the overlay (once): tracked + arrow sets. Then render the filter table.
  if(atlasHl===null){ atlasHl=new Set((d.highlightTags||[]).map(t=>t.toLowerCase())); atlasNav=new Set((d.navTags||[]).map(t=>t.toLowerCase())); atlasArrow=new Set((d.arrowTags||[]).map(t=>t.toLowerCase())); }
  renderAtlasHighlight(d);
}
// Biome index → friendly-ish label (best-effort; index is the ground truth).
const BIOMES=['Grass','Sand','Swamp','Forest','Snow','Stone','Volcanic','Coast','Cave','Vaal','Water','Desert','Special'];
const biomeName=i=>(i>=0&&i<BIOMES.length)?BIOMES[i]:('biome '+i);

// Highlight-rule chips: one per distinct content tag on the atlas. Click to toggle → ONLY matching maps
// are drawn in-game. Active set is pushed to the overlay (persisted there).
// Classify a filter row into a category for the table (and grouping/colour).
function catContent(t){ const s=t.toLowerCase(); if(/not shown|\[dnt\]/.test(s))return'Hidden'; if(/boss/.test(s))return'Boss'; if(/influence/.test(s))return'Influence'; return'Mechanic'; }
function catMap(t){ const s=t.toLowerCase(); if(/citadel/.test(s))return'Citadel'; if(/tower/.test(s))return'Tower'; if(/temple/.test(s))return'Temple'; if(/vaal/.test(s))return'Vaal'; return'Map'; }
// Per-category colour (badge tint).
const CATCOL={Boss:'#e0533a',Mechanic:'#3ca0ff',Influence:'#a06cff',Hidden:'#ff5db1',Citadel:'#e0b341',Castle:'#ef8752','Usable Outpost':'#3dd68c','Player Hideout':'#ffd24d',Tower:'#2fb6a8',Temple:'#d98a2b',Vaal:'#c0395a',Unique:'#c678dd',Merchant:'#5aa9e6',Map:'#8a93a0',Type:'#d98a2b'};
function catBadge(cat){ const c=CATCOL[cat]||'#8a93a0'; return '<span style="display:inline-block;padding:1px 8px;border-radius:10px;font-size:11px;font-weight:600;background:'+c+'26;color:'+c+';border:1px solid '+c+'66">'+esc(cat)+'</span>'; }
// Build the unified filter list (content + map) with {title,count,cat,group}.
function atlasFilterRows(d){
  const rows=[];
  // Kind rows first: tracking one (e.g. "Tower") rings + routes to EVERY map of that archetype.
  (d.allKinds||[]).forEach(t=>rows.push({title:t.tag,count:t.count,group:'Kind',cat:t.tag}));
  // Type rows (#7): maps.json type/tags — unique / lineage / arbiter. One-click route-to-all-of-a-kind.
  (d.allDataTags||[]).forEach(t=>rows.push({title:t.tag,count:t.count,group:'Type',cat:'Type'}));
  (d.allTags||[]).forEach(t=>rows.push({title:t.tag,count:t.count,group:'Content',cat:catContent(t.tag),desc:t.desc}));
  (d.allMaps||[]).forEach(t=>rows.push({title:t.tag,count:t.count,group:'Map',cat:catMap(t.tag)}));
  return rows;
}
let atlasHlSort={key:'count',dir:-1};
function renderAtlasHighlight(d){
  const box=$('#atlasHlTable'); if(!box) return;
  let rows=atlasFilterRows(d);
  if(rows.length===0){ box.innerHTML='<span class="hint-row" style="padding:8px;display:block">No filters yet (open the Atlas + Refresh).</span>'; updateHlCount(); return; }
  if(atlasGroup!=='all') rows=rows.filter(r=>r.group===atlasGroup);
  const flt=($('#atlasHlFilter')?.value||'').trim().toLowerCase();
  if(flt) rows=rows.filter(r=>r.title.toLowerCase().includes(flt)||r.cat.toLowerCase().includes(flt)||r.group.toLowerCase().includes(flt));
  if(atlasHlSelOnly) rows=rows.filter(r=>{const k=r.title.toLowerCase(); return atlasHl.has(k)||atlasNav.has(k)||atlasArrow.has(k);});
  const k=atlasHlSort.key, dir=atlasHlSort.dir;
  rows.sort((a,b)=>{
    const ak=a.title.toLowerCase(), bk=b.title.toLowerCase();
    let v;
    if(k==='count') v=a.count-b.count;
    else if(k==='trk') v=(atlasHl.has(ak)?1:0)-(atlasHl.has(bk)?1:0);
    else if(k==='nav') v=(atlasNav.has(ak)?1:0)-(atlasNav.has(bk)?1:0);
    else if(k==='arw') v=(atlasArrow.has(ak)?1:0)-(atlasArrow.has(bk)?1:0);
    else v=(''+a[k]).localeCompare(''+b[k]);
    return v*dir || a.title.localeCompare(b.title);
  });
  const sa=key=> atlasHlSort.key===key ? (atlasHlSort.dir<0?' ▼':' ▲') : '';
  const cell='display:grid;grid-template-columns:30px 30px 34px 1fr 50px 90px;gap:8px;align-items:center;padding:5px 9px';
  let html='<div style="'+cell+';position:sticky;top:0;background:var(--panel,#1a1a1a);border-bottom:1px solid var(--line);font-weight:600;font-size:11px;text-transform:uppercase;opacity:.75">'
    +'<span data-sort="trk" title="Highlight: ring the map in-game (click to sort)" style="cursor:pointer">&#9745;'+sa('trk')+'</span>'
    +'<span data-sort="nav" title="Nav-to: draw a route to it (click to sort)" style="cursor:pointer">&#8674;'+sa('nav')+'</span>'
    +'<span data-sort="arw" title="Arrow: edge arrow toward it when off-screen (click to sort)" style="cursor:pointer">&#10148;'+sa('arw')+'</span>'
    +'<span data-sort="title" style="cursor:pointer">Title'+sa('title')+'</span>'
    +'<span data-sort="count" style="cursor:pointer;text-align:right">Count'+sa('count')+'</span>'
    +'<span data-sort="cat" style="cursor:pointer">Category'+sa('cat')+'</span></div>';
  html+=rows.map(r=>{
    const key=r.title.toLowerCase(); const trk=atlasHl.has(key), nav=atlasNav.has(key), arw=atlasArrow.has(key);
    return '<div class="hlrow" data-tag="'+esc(r.title)+'" title="click row = toggle Highlight" style="'+cell+';cursor:pointer;border-bottom:1px solid var(--line)'+((trk||nav||arw)?';background:rgba(60,160,255,.14)':'')+'">'
      +'<span style="font-size:15px">'+(trk?'☑':'☐')+'</span>'
      +'<span class="hlnav" data-tag="'+esc(r.title)+'" title="toggle nav-to (route)" style="font-size:15px;cursor:pointer;color:'+(nav?'#3ddc97':'#4a525c')+'">&#8674;</span>'
      +'<span class="hlarw" data-tag="'+esc(r.title)+'" title="toggle off-screen arrow" style="font-size:15px;cursor:pointer;color:'+(arw?'#e0b341':'#4a525c')+'">➤</span>'
      +'<span title="'+esc(r.desc||r.title)+'">'+esc(r.title)+'</span>'
      +'<span class="amono" style="text-align:right">'+r.count+'</span>'
      +'<span>'+catBadge(r.cat)+'</span></div>';
  }).join('');
  box.innerHTML=html;
  $$('#atlasHlTable [data-sort]').forEach(h=>h.onclick=()=>{ const key=h.dataset.sort; if(atlasHlSort.key===key) atlasHlSort.dir*=-1; else atlasHlSort={key,dir:(key==='count'||key==='trk'||key==='nav'||key==='arw')?-1:1}; renderAtlasHighlight(d); });
  $$('#atlasHlTable .hlnav[data-tag]').forEach(a=>a.onclick=e=>{
    e.stopPropagation(); const key=a.dataset.tag.toLowerCase();
    if(atlasNav.has(key)) atlasNav.delete(key); else atlasNav.add(key);
    renderAtlasHighlight(d); postAtlasHighlight();
  });
  $$('#atlasHlTable .hlarw[data-tag]').forEach(a=>a.onclick=e=>{
    e.stopPropagation(); const key=a.dataset.tag.toLowerCase();
    if(atlasArrow.has(key)) atlasArrow.delete(key); else atlasArrow.add(key);
    renderAtlasHighlight(d); postAtlasHighlight();
  });
  $$('#atlasHlTable .hlrow[data-tag]').forEach(row=>row.onclick=()=>{
    const key=row.dataset.tag.toLowerCase();
    if(atlasHl.has(key)) atlasHl.delete(key); else atlasHl.add(key);
    renderAtlasHighlight(d); postAtlasHighlight();
  });
  updateHlCount();
}
// Active-rule chips: one removable chip per tag that has any toggle on, showing which (✓⇢➤). Click ✕ to drop it.
function updateHlCount(){
  const box=$('#atlasActive'); if(!box) return;
  const keys=new Set([...(atlasHl||[]),...(atlasNav||[]),...(atlasArrow||[])]);
  if(keys.size===0){ box.innerHTML='<span class="hint-row" style="opacity:.6">No active rules &mdash; click a row or a Quick set.</span>'; return; }
  // Recover original-case titles from the data.
  const titleOf={}; (atlasData?atlasFilterRows(atlasData):[]).forEach(r=>titleOf[r.title.toLowerCase()]=r.title);
  const chip=k=>{ const t=titleOf[k]||k; const marks=(atlasHl.has(k)?'<span title="Highlight">&#9745;</span>':'')+(atlasNav.has(k)?'<span style="color:#3ddc97" title="Nav">&#8674;</span>':'')+(atlasArrow.has(k)?'<span style="color:#e0b341" title="Arrow">&#10148;</span>':'');
    return '<span class="achip" data-k="'+esc(k)+'" style="display:inline-flex;align-items:center;gap:5px;padding:3px 7px;margin:0 5px 5px 0;border:1px solid var(--line);border-radius:12px;font-size:12px;background:rgba(60,160,255,.10)">'+marks+'<b>'+esc(t)+'</b><span class="achipx" data-k="'+esc(k)+'" style="cursor:pointer;opacity:.6;font-weight:700">&times;</span></span>'; };
  box.innerHTML=[...keys].sort().map(chip).join('');
  $$('#atlasActive .achipx').forEach(x=>x.onclick=()=>{ const k=x.dataset.k; atlasHl.delete(k); atlasNav.delete(k); atlasArrow.delete(k); renderAtlasHighlight(atlasData); postAtlasHighlight(); });
}
// Push the active rules (original-case) to the overlay.
async function postAtlasHighlight(){
  // Build {tag,color,track,nav,arrow} rules: colour = the row's category colour, so in-game rings match the table.
  const rows=atlasData?atlasFilterRows(atlasData):[];
  const rules=rows.filter(r=>{const k=r.title.toLowerCase(); return atlasHl.has(k)||atlasNav.has(k)||atlasArrow.has(k);})
    .map(r=>{const k=r.title.toLowerCase(); return {tag:r.title, color:(CATCOL[r.cat]||'#3ca0ff'), track:atlasHl.has(k), nav:atlasNav.has(k), arrow:atlasArrow.has(k)};});
  // Retain saved targets absent from this character's current atlas.
  const posted=new Set(rules.map(r=>r.tag.toLowerCase()));
  for(const k of new Set([...atlasHl,...atlasNav,...atlasArrow])){
    if(!posted.has(k)) rules.push({tag:k,track:atlasHl.has(k),nav:atlasNav.has(k),arrow:atlasArrow.has(k)});
  }
  try{ await fetch('/api/atlas-highlight',{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify({rules})}); }catch(e){}
}
$('#atlasHlClear')?.addEventListener('click',()=>{ atlasHl.clear(); atlasNav.clear(); atlasArrow.clear(); if(atlasData) renderAtlasHighlight(atlasData); postAtlasHighlight(); });
$('#atlasHlFilter')?.addEventListener('input',()=>{ if(atlasData) renderAtlasHighlight(atlasData); });
$('#atlasHlSelOnly')?.addEventListener('click',e=>{ atlasHlSelOnly=!atlasHlSelOnly; e.target.classList.toggle('on',atlasHlSelOnly); if(atlasData) renderAtlasHighlight(atlasData); });
$('#atlasHelp')?.addEventListener('click',()=>{ const b=$('#atlasHelpBox'); if(b) b.hidden=!b.hidden; });
// Group filter chips (All / Kind / Content / Map).
$$('[data-group]').forEach(b=>b.addEventListener('click',()=>{ atlasGroup=b.dataset.group; $$('[data-group]').forEach(x=>x.classList.toggle('on',x===b)); if(atlasData) renderAtlasHighlight(atlasData); }));
// Quick presets: select matching rows and flip the relevant toggles in one click.
const ATLAS_PRESETS={
  castles: {m:r=>r.group==='Kind'&&r.title==='Castle', trk:1,nav:1,arw:1},
  outposts:{m:r=>r.group==='Kind'&&r.title==='Usable Outpost', trk:1,nav:0,arw:0},
  citadels:{m:r=>r.cat==='Citadel'||/citadel/i.test(r.title), trk:1,nav:1,arw:1},
  deadly:  {m:r=>/deadly/i.test(r.title),                     trk:1,nav:1,arw:0},
  bosses:  {m:r=>/boss/i.test(r.title),                       trk:1,nav:0,arw:0},
  towers:  {m:r=>r.cat==='Tower'||/tower/i.test(r.title),     trk:1,nav:1,arw:0},
  uniques: {m:r=>r.cat==='Unique'||/unique/i.test(r.title),   trk:1,nav:1,arw:0},
};
$$('#atlasPresets [data-preset]').forEach(b=>b.addEventListener('click',()=>{
  const p=ATLAS_PRESETS[b.dataset.preset]; if(!p||!atlasData) return;
  atlasFilterRows(atlasData).filter(p.m).forEach(r=>{ const k=r.title.toLowerCase(); if(p.trk)atlasHl.add(k); if(p.nav)atlasNav.add(k); if(p.arw)atlasArrow.add(k); });
  renderAtlasHighlight(atlasData); postAtlasHighlight();
}));

// Live-nodes grid: each row is a real atlas node. Click a row to SELECT it → the overlay highlights
// it in-game (projection calibration loop). Selection is the set of element addresses.
function renderAtlasNodes(d, f){
  let list=d.nodeList||[];
  if(f) list=list.filter(n=> (''+n.id).includes(f) || biomeName(n.biome).toLowerCase().includes(f)
      || (n.map||'').toLowerCase().includes(f) || (n.hasContent&&'content'.includes(f))
      || (!n.visited&&'unvisited'.includes(f)) || ('biome '+n.biome).includes(f)
      || (n.tags||[]).some(t=>t.toLowerCase().includes(f)));   // match on map name + content names
  if(list.length===0){ $('#atlasList').innerHTML='<div class="hint-row">No live nodes (open the Atlas in-game, then Refresh).</div>'; return; }
  // Content nodes first (the interesting ones), then by tag count.
  list=list.slice().sort((a,b)=>((b.tags||[]).length)-((a.tags||[]).length));
  const head='<div class="arow ahead nrow"><span>Map</span><span>Content</span><span>Biome</span><span>Pos</span></div>';
  const body=list.slice(0,1200).map(n=>{
    const sel=atlasSel.has(n.el)?' sel':'';
    const hot=((n.map&&atlasHl.has(n.map.toLowerCase()))||(n.tags||[]).some(t=>atlasHl.has(t.toLowerCase())));
    const val=(n.tags&&n.tags.length)?' val':'';
    const content=(n.tags||[]).map(t=>'<span class="ntag tc">'+esc(t)+'</span>').join(' ')||'<span class="hint-row">—</span>';
    return '<div class="arow nrow'+val+sel+(hot?' sel':'')+'" data-el="'+esc(n.el)+'">'
      +'<span title="'+esc(n.map||'')+'">'+esc(n.map||'—')+(n.visited?' <span class="ntag tv">✓</span>':'')+'</span>'
      +'<span>'+content+'</span><span>'+esc(biomeName(n.biome))+'</span>'
      +'<span class="amono">('+n.x+','+n.y+')</span></div>';
  }).join('');
  $('#atlasList').innerHTML=head+body
    +'<div class="hint-row" style="margin-top:10px">'+(I18N.html.atlasNodeHint||'<b>Click a node row to highlight it in-game</b> (drives the overlay’s atlas highlight — use it to confirm positions / calibrate). Click again to deselect.')+' '+Math.min(list.length,1200)+' / '+list.length+'</div>';
  $$('#atlasList .nrow[data-el]').forEach(row=>row.onclick=()=>{
    const el=row.dataset.el;
    if(atlasSel.has(el)) atlasSel.delete(el); else atlasSel.add(el);
    row.classList.toggle('sel',atlasSel.has(el));
    postAtlasSel();
  });
}
async function postAtlasSel(){ try{ await fetch('/api/atlas-select',{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify({els:[...atlasSel]})}); }catch(e){} }

$('#atlasRefresh')?.addEventListener('click',loadAtlas);
$('#atlasSearch')?.addEventListener('input',()=>{ if(atlasData) renderAtlas(); });
$$('#atlasViewCatalog,#atlasViewRegion,#atlasViewNodes').forEach(b=>b?.addEventListener('click',()=>{
  atlasView=b.dataset.view;
  $$('#atlasViewCatalog,#atlasViewRegion,#atlasViewNodes').forEach(x=>x.classList.toggle('on',x===b));
  renderAtlas();
}));

/* ── left rail ── */
function renderState(){
  const s=state; if(!s) return;
  const hp=Math.max(0,Math.min(100,s.hpPct||0)), mp=Math.max(0,Math.min(100,s.manaPct||0)), es=Math.max(0,Math.min(100,s.esPct||0));
  $('#hpBar').style.width=hp+'%'; $('#mpBar').style.width=mp+'%'; $('#esBar').style.width=es+'%';
  $('#hpNum').textContent=hp.toFixed(0)+'%'; $('#mpNum').textContent=mp.toFixed(0)+'%'; $('#esNum').textContent=es.toFixed(0)+'%';
  const areaName=(s.areaName&&s.areaName!==s.areaCode)?s.areaName:'';
  $('#kAreaName').textContent=areaName||s.areaCode||'—';
  $('#kArea').textContent=s.areaCode||'—';
  const act=s.areaAct||0;
  $('#kAlvl').textContent=(act?T('Act '+act)+' · ':'')+(s.areaLevel?T('lvl '+s.areaLevel):'—');
  $('#kMap').textContent=T(s.mapVisible?'yes':'no');
  $('#kFlask').textContent=T(s.autoFlask?'on':'off')+(s.flask?' · '+T(s.flask):'');
  const fs=$('#flaskState'); if(fs) fs.textContent=T(s.autoFlask?'ON':'OFF')+(s.flask?' · '+T(s.flask):'');
  $('#cEnt').textContent=s.entityCount||0;
  $('#cPoi').textContent=s.poiCount||0;
  $('#cMon').textContent=(s.counts&&s.counts.Monster)||0;
  $('#cLm').textContent=s.landmarkCount||0;
  $('#areaChip').innerHTML = esc(areaName||s.areaCode||'—') + ' <b>·</b> ' + T(s.inGame?'in game':'town/menu');

  // Runeshape monoliths (from /state): each monolith's value-tier header (best ex · anchor · N holes)
  // with its priced reward rows. Sorted server-side by value; hidden when the area has none.
  const mc=$('#monoCard'), ml=$('#monoList');
  const monos=(s.monoliths||[]).slice().sort((a,b)=>(b.bestEx||0)-(a.bestEx||0));
  if(monos.length){
    mc.hidden=false;
    ml.innerHTML = monos.map(m=>{
      const tier = (m.bestEx||0)>=30 ? '#66e066' : (m.bestEx||0)>=18 ? '#e6c84d' : '#cfcfcf';
      const hdr = (m.bestEx>0?('<b style="color:'+tier+'">'+fmtPrice(m.bestEx)+'</b> · '):'')
                + esc(m.anchor||'?') + ' · ' + (m.holes||0) + 'h' + (m.collected?' · <span style="opacity:.6">collected</span>':'');
      const rows=(m.rewards||[]).filter(r=>r.ex>0).slice(0,6)
        .map(r=>'<div style="display:flex;justify-content:space-between;gap:8px"><span>'+esc(r.name)+(r.count>1?(' ×'+r.count):'')+'</span><span style="opacity:.85">'+fmtPrice(r.ex)+'</span></div>').join('');
      return '<div style="margin:0 0 9px"><div style="margin-bottom:2px">'+hdr+'</div>'
           + '<div style="font-size:12px;opacity:.9;padding-left:8px">'+(rows||'<span style="opacity:.6">no priced rewards</span>')+'</div></div>';
    }).join('');
  } else { mc.hidden=true; ml.innerHTML=''; }

  // Zone leveling notes (from /api/zone): title + note text, hidden when there's nothing to show.
  const zn=$('#zoneNotes');
  if(zone && (zone.notes||'').trim()){
    zn.hidden=false;
    zn.innerHTML='<div class="zt">'+esc(zone.title||zone.name||'')+'</div>'+esc(zone.notes);
  } else { zn.hidden=true; }
}

// Update banner: show a download link if a newer version exists on GitHub (best-effort).
async function checkVersion(){
  try{
    const v=await getJSON('/api/version');
    if(v && v.updateAvailable){
      const b=$('#updateBanner'); if(!b) return;
      const m=$('#updateMsg'); if(m) m.textContent=' — '+(v.latest||'')+' (you have v'+(v.current||'?')+')';
      b.href=v.url||'#'; b.hidden=false; b.style.display='flex';
    }
  }catch(e){}
}

/* ── expedition planner tab ── */
let expData=null, expSettings=null, expWired=false;
async function pollExpedition(forceControls){
  try{
    expData = await getJSON('/api/expedition');
    if(!expSettings || forceControls){
      expSettings = JSON.parse(JSON.stringify(expData.settings || {}));
      renderExpeditionControls();
    }
    renderExpeditionLive();
  }catch(e){}
}
async function saveExpedition(payload){
  try{
    const r = await fetch('/api/expedition/settings',{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify(payload||expSettings)});
    const j = await r.json();
    if(j && j.settings){ expSettings = j.settings; }
    const el=$('#savedMsgExp'); if(el){ el.classList.add('show'); clearTimeout(el._t); el._t=setTimeout(()=>el.classList.remove('show'),1400); }
    pollExpedition(false);
  }catch(e){}
}
async function expAction(act){
  try{
    const r=await fetch('/api/expedition/action',{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify({action:act})});
    const j=await r.json();
    await pollExpedition(false);
    if(!j.ok && j.error) $('#expStatus').textContent=j.error;
  }catch(e){}
}
function renderExpeditionControls(){
  if(!expSettings || !expData) return;
  $$('[data-exp]').forEach(el=>{ el.checked = !!expSettings[el.dataset.exp]; });
  $$('[data-expc]').forEach(el=>{ if(expSettings[el.dataset.expc]) el.value = expSettings[el.dataset.expc]; });
  $$('[data-expn]').forEach(el=>{ const v=expSettings[el.dataset.expn]; if(v!==undefined) el.value = v; });
  $$('[data-exps]').forEach(el=>{ const v=expSettings[el.dataset.exps]; if(v!==undefined) el.value = v; });

  const present = new Set(expData.presentDangerKeys || []);
  const warns = new Set(expSettings.warnKeys || []);
  const dc = $('#expDangerChips');
  if(dc && expData.dangerCatalog){
    dc.innerHTML = expData.dangerCatalog.map(d=>{
      const on = warns.has(d.key);
      const here = present.has(d.key);
      const style = on ? 'border-color:#e05252;background:rgba(224,82,82,.22);color:#ffaaaa' : '';
      const dot = here ? '<span style="display:inline-block;width:7px;height:7px;border-radius:50%;background:#ff5555;margin-right:5px" title="Present in current area"></span>' : '';
      return '<button class="chip'+(on?' on':'')+'" data-warn="'+esc(d.key)+'" style="'+style+'">'+dot+esc(d.label)+'</button>';
    }).join('');
    $$('#expDangerChips [data-warn]').forEach(b=>b.onclick=()=>{
      const k=b.dataset.warn;
      const set=new Set(expSettings.warnKeys||[]);
      if(set.has(k)) set.delete(k); else set.add(k);
      expSettings.warnKeys=[...set];
      renderExpeditionControls();
      saveExpedition();
    });
  }

  const ut = $('#expUpsideTable');
  if(ut && expData.upsideCatalog){
    const rw = expSettings.remnantWeights || {};
    ut.innerHTML = expData.upsideCatalog.map(u=>{
      const cur = rw[u.key] || {multiplier:u.defMult, increase:u.defInc};
      return '<div style="display:flex;align-items:center;justify-content:space-between;gap:6px;padding:6px 8px;border:1px solid var(--border);border-radius:6px;font-size:12px">'
        +'<span>'+esc(u.label)+'</span>'
        +'<span style="display:flex;gap:4px;align-items:center">'
        +'<span style="opacity:.6">×</span><input class="numin" type="number" step="0.05" min="0" max="10" style="width:52px" data-rwk="'+esc(u.key)+'" data-rwf="multiplier" value="'+cur.multiplier+'">'
        +'<span style="opacity:.6">+</span><input class="numin" type="number" step="0.05" min="0" max="10" style="width:52px" data-rwk="'+esc(u.key)+'" data-rwf="increase" value="'+cur.increase+'">'
        +'</span></div>';
    }).join('');
    $$('#expUpsideTable [data-rwk]').forEach(inp=>inp.onchange=()=>{
      const k=inp.dataset.rwk, f=inp.dataset.rwf;
      expSettings.remnantWeights = expSettings.remnantWeights || {};
      expSettings.remnantWeights[k] = expSettings.remnantWeights[k] || {multiplier:1, increase:0};
      expSettings.remnantWeights[k][f] = parseFloat(inp.value)||0;
      saveExpedition();
    });
  }
}
function renderExpeditionLive(){
  const d = expData; if(!d) return;
  const st = $('#expStatus');
  if(!d.settings?.enabled) st.textContent = 'Planner disabled';
  else if(!d.hasEncounter) st.textContent = 'No expedition in area';
  else if(d.detonated) st.textContent = 'detonated';
  else st.textContent = (d.isLogbook ? 'Logbook · ' : 'Map · ') + d.searchState;

  const btnStart = $('#expStart'), btnStop = $('#expStop');
  if(btnStart){ btnStart.disabled = !!d.startBlockedReason; btnStart.title=d.startBlockedReason||''; }
  if(btnStop) btnStop.hidden = d.searchState !== 'searching';

  const present = new Set(d.presentDangerKeys || []);
  $$('#expDangerChips [data-warn]').forEach(b=>{
    const has = present.has(b.dataset.warn);
    b.style.boxShadow = has ? '0 0 0 1px rgba(255,100,100,.7)' : '';
  });

  const sum = $('#expSummary');
  if(sum){
    if(!d.hasEncounter){
      sum.innerHTML = '<span style="opacity:.65;font-size:12px">Enter a map or Logbook with an Expedition encounter to scan remnants and plan explosive placement.</span>';
    } else {
      const chip = (k,v,col)=>'<span class="chip" style="cursor:default'+(col?';color:'+col:'')+'">'+k+': <b>'+v+'</b></span>';
      sum.innerHTML =
        chip('Explosives', d.counterVerified ? d.remainingExplosives+'/'+d.totalExplosives : 'HUD count unavailable', '#ffd24d') +
        chip('Radius', Math.round(d.radiusGrid)+'g'+(d.radiusBonusPct?' (+'+d.radiusBonusPct+'%)':'')) +
        chip('Range', Math.round(d.rangeGrid)+'g'+(d.rangeBonusPct?' (+'+d.rangeBonusPct+'%)':'')) +
        chip('Remnants', d.remnantCount) +
        chip('Runic', d.runicCount, '#73a6ff') +
        chip('Chests', d.chestCount, '#e6c84d') +
        (d.monolithCount ? chip('Monoliths', d.monolithCount+' ('+Math.round(d.monolithTotalEx)+' ex)', '#66e066') : '') +
        (d.caveCount ? chip('Caves', d.caveCount, '#66e066') : '') +
        (d.bossCount ? chip('Boss', d.bossCount, '#ff7300') : '') +
        (d.warningCount ? chip('Avoid (Red X)', d.warningCount, '#ff6666') : '');
    }
  }

  const sw = $('#expStepsWrap'), tbl = $('#expStepsTbl'), hdr = $('#expScoreHdr');
  if(d.plan && d.plan.steps && d.plan.steps.length){
    sw.hidden = false;
    hdr.innerHTML = 'Best Score: <b style="color:#66e066">'+d.plan.totalScore.toFixed(2)+'</b>'
      + (d.plan.totalMonolithEx>0 ? ' · Captured Monoliths: <b style="color:#ffd24d">'+Math.round(d.plan.totalMonolithEx)+' ex</b>' : '')
      + ' · '+d.plan.iterations+' iters · '+(d.plan.elapsedMs/1000).toFixed(1)+'s'
      + (d.plan.warningsHit>0 ? ' · <b style="color:#ff6666">WARNING: '+d.plan.warningsHit+' avoided remnant(s) hit</b>' : ' · <span style="color:#66e066">0 warnings hit</span>');
    tbl.innerHTML = '<tr style="border-bottom:1px solid var(--border);opacity:.7;text-align:left"><th>#</th><th>Grid</th><th>+Score</th><th>Running</th><th>+Rem</th><th>+Loot</th><th>Warn</th><th>High-Value Capture</th></tr>'
      + d.plan.steps.map(s=>'<tr style="border-bottom:1px solid rgba(255,255,255,.05)">'
        +'<td style="padding:3px 6px;color:#ffd24d">#'+s.index+'</td>'
        +'<td style="padding:3px 6px">('+s.x+','+s.y+')</td>'
        +'<td style="padding:3px 6px;color:#66e066">+'+s.scoreDiff.toFixed(2)+'</td>'
        +'<td style="padding:3px 6px">'+s.runningScore.toFixed(2)+'</td>'
        +'<td style="padding:3px 6px">'+(s.newRemnants||'-')+'</td>'
        +'<td style="padding:3px 6px">'+(s.newLoot||'-')+'</td>'
        +'<td style="padding:3px 6px;color:'+(s.warnings?'#ff5555':'inherit')+'">'+(s.warnings||'-')+'</td>'
        +'<td style="padding:3px 6px;color:#ffd24d">'+esc(s.note||'')+'</td></tr>').join('');
  } else { sw.hidden = true; }

  const rw = $('#expRemnantsWrap'), rl = $('#expRemnantsList');
  if(d.remnants && d.remnants.length){
    rw.hidden = false;
    rl.innerHTML = d.remnants.map(r=>{
      const bad = !!r.warning;
      const bdr = bad ? 'border-color:#e05252;background:rgba(224,82,82,.10)' : '';
      return '<div style="padding:6px 8px;border:1px solid var(--border);border-radius:6px;'+bdr+'">'
        +'<div style="display:flex;justify-content:space-between;margin-bottom:2px"><span style="opacity:.7">('+r.x+','+r.y+')</span>'
        +(bad ? '<b style="color:#ff6666">X '+esc(r.warning)+'</b>' : '<span style="color:#66e066">Safe</span>')+'</div>'
        +'<div style="opacity:.85;line-height:1.35">'+r.mods.map(m=>'<span style="color:'+(m.startsWith('-')?'#f28b82':'#81c995')+'">'+esc(m)+'</span>').join(' · ')+'</div></div>';
    }).join('');
  } else { rw.hidden = true; }
}
function wireExpedition(){
  if(expWired) return; expWired=true;
  $('#expStart')?.addEventListener('click',()=>expAction('start'));
  $('#expStop')?.addEventListener('click',()=>expAction('stop'));
  $('#expClear')?.addEventListener('click',()=>expAction('clear'));
  $('#expReset')?.addEventListener('click',()=>saveExpedition({resetDefaults:true}).then(()=>pollExpedition(true)));
  $$('[data-exp]').forEach(el=>el.addEventListener('change',()=>{ if(!expSettings)return; expSettings[el.dataset.exp]=el.checked; saveExpedition(); }));
  $$('[data-expc]').forEach(el=>el.addEventListener('change',()=>{ if(!expSettings)return; expSettings[el.dataset.expc]=el.value; saveExpedition(); }));
  $$('[data-expn]').forEach(el=>el.addEventListener('change',()=>{ if(!expSettings)return; expSettings[el.dataset.expn]=parseFloat(el.value)||0; saveExpedition(); }));
  $$('[data-exps]').forEach(el=>el.addEventListener('change',()=>{ if(!expSettings)return; expSettings[el.dataset.exps]=el.value; saveExpedition(); }));
}

wireSettings(); wireHpBars(); wireTerrain(); wireGround(); wireHover(); wireStashValue(); wireMono(); wireExchange(); wireExpedition();
// Language switch: persist, then reload so every view re-renders in the new language.
$('#langSel').onchange=async e=>{ await saveSetting('language', e.target.value); location.reload(); };
initI18n().then(()=>{
  loadIcons().then(()=>{ loadSettings(); loadFilters(); }); // Rules is the default tab
  tick(); setInterval(tick, 1000);
  pollPrices(); setInterval(pollPrices, 60000);   // rates for the price units
  checkVersion();
});
</script>
</body>
</html>
""";
}
