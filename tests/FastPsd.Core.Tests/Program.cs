using System.Diagnostics;
using FastPsd.Core.Compose;
using FastPsd.Core.Psd;
using FastPsd.Core.Settings;
using FastPsd.Core.State;

// 使い方: FastPsd.Core.Tests <rules.psd> [合成テスト用PSDのフォルダ] [速度確認用PSD]
if (args.Length >= 3 && args[0] == "--render")
{
    // デバッグ用: PSD を CPU 版で合成して PPM（白背景）に書き出す
    using var rp = PsdFile.Open(args[1]);
    var rs = StateResolver.Resolve(new StateInput { Psd = rp, Rules = new RuleOptions { Asterisk = false, Exclamation = false } });
    var rplan = RenderPlanner.Build(rp, rs);
    void Dump(List<RenderOp> ops, string ind)
    {
        foreach (var op in ops)
        {
            switch (op)
            {
                case LayerOp l: Console.WriteLine($"{ind}Layer {l.Layer.Key} op={l.Opacity:F2} {l.Blend}"); break;
                case GroupOp g: Console.WriteLine($"{ind}Group {g.Group?.Key} op={g.Opacity:F2} {g.Blend}"); Dump(g.Children, ind + "  "); break;
                case ClipOp c: Console.WriteLine($"{ind}Clip op={c.Opacity:F2} {c.Blend}"); Dump([c.Base], ind + "  base "); Dump(c.Clipped, ind + "  clip "); break;
            }
        }
    }
    Dump(rplan.Ops, "");
    var img = new CpuCompositor(rp).Render(rplan);
    using var o = File.Create(args[2]);
    var header = System.Text.Encoding.ASCII.GetBytes($"P6\n{rp.Width} {rp.Height}\n255\n");
    o.Write(header);
    for (int i = 0; i < rp.Width * rp.Height; i++)
    {
        float a = img[i * 4 + 3];
        for (int k = 0; k < 3; k++) o.WriteByte((byte)Math.Clamp(MathF.Round((img[i * 4 + k] + 1 - a) * 255), 0, 255));
    }
    return 0;
}

int failures = 0;
void Check(bool cond, string name)
{
    if (cond) Console.WriteLine($"  OK   {name}");
    else { Console.WriteLine($"  FAIL {name}"); failures++; }
}

string rulesPath = args.Length > 0 ? args[0] : "rules.psd";
using (var psd = PsdFile.Open(rulesPath))
{
    Console.WriteLine("[キー]");
    Check(psd.ByKey.ContainsKey("!体/体"), "フォルダの中のキー");
    Check(psd.ByKey.ContainsKey("口/*口A/閉"), "入れ子のキー");
    Check(psd.ByKey.ContainsKey("重複") && psd.ByKey.ContainsKey("重複#1"), "同名レイヤーは #1 で区別");
    Check(psd.ByKey["重複"].Index < psd.ByKey["重複#1"].Index, "同名は上から #なし, #1");

    bool V(VisibilityState s, string key) => s.EffectiveVisible[psd.ByKey[key].Index];
    VisibilityState R(RuleOptions? rules = null, SettingSet? set = null, IReadOnlyList<LayerOverrides>? ov = null,
                      double vol = -1, MouthMode mouth = MouthMode.VolumePriority, Vowel vowel = Vowel.Silent) =>
        StateResolver.Resolve(new StateInput
        {
            Psd = psd, Rules = rules ?? new RuleOptions(), Settings = set, Overrides = ov ?? [],
            VoiceVolume = vol, Mouth = mouth, Fps = 30, Vowel = vowel,
        });

    Console.WriteLine("[ルール]");
    var s0 = R();
    Check(V(s0, "目/*通常目") && !V(s0, "目/*閉じ目") && !V(s0, "目/*ジト目"), "「*」: 一番上の表示中だけ残る");
    Check(V(s0, "!体") && V(s0, "!体/体"), "「!」: 非表示のフォルダも表示");
    Check(V(s0, "!輪郭"), "「!」: 非表示のレイヤーも表示");
    var sOff = R(new RuleOptions { Asterisk = false, Exclamation = false });
    Check(V(sOff, "目/*通常目") && V(sOff, "目/*閉じ目"), "「*」オフ: 両方表示のまま");
    Check(!V(sOff, "!体") && !V(sOff, "!輪郭"), "「!」オフ: 非表示のまま");

    Console.WriteLine("[上書き]");
    var o1 = new LayerOverrides(); o1.Visible["目/*ジト目"] = true;
    var s1 = R(ov: [o1]);
    Check(V(s1, "目/*ジト目") && !V(s1, "目/*通常目") && !V(s1, "目/*閉じ目"), "「*」要素を表示すると兄弟が消える");
    var o2 = new LayerOverrides(); o2.Select["口"] = "口/*口B";
    var s2 = R(ov: [o2]);
    Check(V(s2, "口/*口B") && !V(s2, "口/*口A"), "選択（Select）");
    var o3 = new LayerOverrides(); o3.Visible["目/*閉じ目"] = true;
    var s3 = R(ov: [o1, o3]);
    Check(V(s3, "目/*閉じ目") && !V(s3, "目/*ジト目"), "後の上書きが勝つ");
    var o4 = new LayerOverrides(); o4.Visible["!輪郭"] = false;
    Check(V(R(ov: [o4]), "!輪郭"), "「!」は上書きで消せない");
    var json = o1.ToJson();
    Check(LayerOverrides.FromJson(json).Visible["目/*ジト目"], "差分のJSON往復");

    Console.WriteLine("[スライダー]");
    var slider = new SettingSet { SliderGroups = ["腕"] };
    var o5 = new LayerOverrides(); o5.Select["腕"] = "腕/腕2";
    var s5 = R(set: slider, ov: [o5]);
    Check(V(s5, "腕/腕2") && !V(s5, "腕/腕0") && !V(s5, "腕/腕1"), "スライダーは選んだ1つだけ表示");
    var s5b = R(set: slider);
    Check(V(s5b, "腕/腕0") && V(s5b, "腕/腕1"), "選択がなければPSDの状態のまま");

    Console.WriteLine("[口パク]");
    var lip = new SettingSet { LipSensitivityPercent = 50, LipSyncs = [new LipSyncSetting { TargetKey = "口/*口A", Frames = ["口/*口A/開", "口/*口A/半", "口/*口A/閉"] }] };
    Check(V(R(set: lip, vol: -1), "口/*口A/閉"), "セリフなし → 閉");
    Check(V(R(set: lip, vol: 0.05), "口/*口A/閉"), "0.05 → 閉");
    Check(V(R(set: lip, vol: 0.1), "口/*口A/半") && !V(R(set: lip, vol: 0.1), "口/*口A/閉"), "0.1 → 半");
    Check(V(R(set: lip, vol: 0.15), "口/*口A/開"), "0.15 → 開");
    Check(V(R(set: lip, vol: 0.9), "口/*口A/開"), "感度以上 → 開");
    Check(V(R(set: lip, vol: 0.15, mouth: MouthMode.AlwaysClosed), "口/*口A/閉"), "常に閉じる");
    Check(V(R(set: lip, vol: -1, mouth: MouthMode.AlwaysOpen), "口/*口A/開"), "常に開く");
    {
        var tr = StateResolver.Resolve(new StateInput { Psd = psd, Settings = lip, VoiceVolume = 0.1, Fps = 30, TraceLip = true }).LipTrace;
        Check(tr != null && tr.Count == 1 && tr[0].Active && tr[0].Open == 1 && tr[0].ShownKey == "口/*口A/半" && tr[0].FrameCount == 3, "口パクの判定内容（記録用）");
        Check(R(set: lip, vol: 0.1).LipTrace == null, "記録しないときは判定内容を作らない");
        var trOff = StateResolver.Resolve(new StateInput { Psd = psd, Settings = lip, VoiceVolume = 0.1, Fps = 30, TraceLip = true,
            Overrides = [new LayerOverrides { Visible = { ["口"] = false } }] }).LipTrace;
        Check(trOff != null && trOff.Count == 1 && !trOff[0].Active && trOff[0].Open == -1, "対象が非表示なら「止」として記録");
    }
    var sLipB = R(set: lip, ov: [o2], vol: 0.15);
    Check(!V(sLipB, "口/*口A/開") && V(sLipB, "口/*口B"), "対象の差分が非表示なら動かない");

    // 動く条件は「設定した差分（対象）がオンのとき」だけ。コマとして使っている差分がオンかどうかは関係ない（v0.1.5 から）
    // 対象をフォルダではなく「開いた口」のレイヤーにした場合
    var lipOnLayer = new SettingSet { LipSensitivityPercent = 50, LipSyncs = [new LipSyncSetting { TargetKey = "口/*口A/開", Frames = ["口/*口A/開", "口/*口A/半", "口/*口A/閉"] }] };
    Check(!V(R(set: lipOnLayer, vol: 0.15), "口/*口A/開") && V(R(set: lipOnLayer, vol: 0.15), "口/*口A/閉"), "対象がオフ（閉じた口だけがオン）なら動かない");
    var openOn = new LayerOverrides(); openOn.Visible["口/*口A/開"] = true;
    Check(V(R(set: lipOnLayer, ov: [openOn], vol: 0.15), "口/*口A/開") && !V(R(set: lipOnLayer, ov: [openOn], vol: 0.15), "口/*口A/閉"), "対象（開）をオン・声あり → 開");
    Check(V(R(set: lipOnLayer, ov: [openOn], vol: -1), "口/*口A/閉") && !V(R(set: lipOnLayer, ov: [openOn], vol: -1), "口/*口A/開"), "対象（開）をオン・声なし → 閉");
    var blinkOnLayer = new SettingSet { Blinks = [new BlinkSetting { TargetKey = "目/*通常目", Frames = ["目/*通常目", "目/*ジト目", "目/*閉じ目"], RandomInterval = false, IntervalMinSeconds = 1, FrameLength = 1 }] };
    var stB = StateResolver.Resolve(new StateInput { Psd = psd, Settings = blinkOnLayer, Fps = 30, ItemFrame = 32 });
    Check(stB.EffectiveVisible[psd.ByKey["目/*閉じ目"].Index], "目パチ: 対象（開いた目）がオンなら動く");
    var stB2 = StateResolver.Resolve(new StateInput { Psd = psd, Settings = blinkOnLayer, Fps = 30, ItemFrame = 32, Overrides = [o1] });
    Check(stB2.EffectiveVisible[psd.ByKey["目/*ジト目"].Index] && !stB2.EffectiveVisible[psd.ByKey["目/*閉じ目"].Index], "目パチ: 対象がオフ（ジト目を選択）なら動かない");

    // 平らに並んだ口（口A＝開、口B＝閉）で、口Aに口パクを設定した場合。ここでは 目/*通常目＝口A、目/*閉じ目＝口B に見立てる
    var flat = new SettingSet { LipSensitivityPercent = 50, LipSyncs = [new LipSyncSetting { TargetKey = "目/*通常目", Frames = ["目/*通常目", "目/*閉じ目"] }] };
    var selB = new LayerOverrides(); selB.Select["目"] = "目/*閉じ目";
    var selA = new LayerOverrides(); selA.Select["目"] = "目/*通常目";
    Check(V(R(set: flat, vol: 0.15), "目/*通常目"), "口A/口B: 口Aがオン・声あり → 口A（開）");
    Check(V(R(set: flat, vol: -1), "目/*閉じ目"), "口A/口B: 口Aがオン・声なし → 口B（閉）");
    Check(V(R(set: flat, ov: [selB], vol: 0.15), "目/*閉じ目") && !V(R(set: flat, ov: [selB], vol: 0.15), "目/*通常目"), "口Bを選ぶ（口Aがオフ） → 声があっても口Bのまま");
    Check(V(R(set: flat, ov: [selA], vol: -1), "目/*閉じ目"), "口Aを選ぶ → 口パクは動く");
    Check(V(R(set: flat, ov: [selB], vol: -1, mouth: MouthMode.AlwaysOpen), "目/*閉じ目"), "対象がオフなら「常に開く」でも動かない");

    // あかね（無想りんね式）と同じ形: 「*」なしの口が並び、対象＝開き、コマ＝開き→通常
    var noAst = new RuleOptions { Asterisk = false };
    var closedOnly = new LayerOverrides(); closedOnly.Visible["目/*通常目"] = false; closedOnly.Visible["目/*閉じ目"] = true;
    var bothOn = new LayerOverrides(); bothOn.Visible["目/*通常目"] = true; bothOn.Visible["目/*閉じ目"] = true;
    bool Only(VisibilityState st, string key) => V(st, key) && !V(st, key == "目/*通常目" ? "目/*閉じ目" : "目/*通常目");
    Check(Only(R(noAst, flat, [closedOnly], 0.15), "目/*閉じ目"), "あかね型: 通常だけオン（開きはオフ） → 口パクは動かず通常のまま");
    Check(Only(R(noAst, flat, [bothOn], 0.15), "目/*通常目") && Only(R(noAst, flat, [bothOn], -1), "目/*閉じ目"), "あかね型: 開きもオン → 口パクが動き、口は1つだけ");

    // 開き具合の計算が YMM4 標準と同じか（標準: rate = 声×10×感度/100、番号 = (int)(コマ数×(1-rate))）
    {
        bool sameAsStd = true;
        foreach (var n in new[] { 2, 3, 4, 5 })
            foreach (var sens in new[] { 11.1, 50.0, 100.0, 250.0 })
                for (double v = -1; v <= 0.5; v += 0.0025)
                {
                    double rate = v == -1 ? 0 : Math.Clamp(v * 10 * sens / 100, 0, 1);
                    int stdIndex = Math.Clamp((int)(n * (1 - rate)), 0, n - 1);
                    if (StateResolver.LipFrameIndex(n, MouthMode.VolumePriority, v, sens) != n - 1 - stdIndex) sameAsStd = false;
                }
        Check(sameAsStd, "開き具合の段階が YMM4 標準の計算と一致（コマ2〜5枚・感度11.1〜250%）");
        Check(StateResolver.LipFrameIndex(2, MouthMode.VolumePriority, 0.05, 100) == 0 && StateResolver.LipFrameIndex(2, MouthMode.VolumePriority, 0.051, 100) == 1, "感度100%・2枚: 声0.05より大きいと開く");
    }

    Console.WriteLine("[目パチの連動差分（v1.4.1）]");
    {
        // 目/*通常目（開）→ 目/*閉じ目（閉）。固定1秒・1コマ1フレーム → 0 フレーム目は開、31 フレーム目は閉
        BlinkSetting B(string target, string open, string close, Dictionary<string, List<string>> links) =>
            new() { TargetKey = target, Frames = [open, close], RandomInterval = false, IntervalMinSeconds = 1, FrameLength = 1, FrameLinks = links };
        VisibilityState At(SettingSet set, long frame, IReadOnlyList<LayerOverrides>? ov = null) =>
            StateResolver.Resolve(new StateInput { Psd = psd, Settings = set, Fps = 30, ItemFrame = frame, Overrides = ov ?? [] });
        var eye = B("目/*通常目", "目/*通常目", "目/*閉じ目", new() { ["目/*通常目"] = ["!輪郭", "腕"], ["目/*閉じ目"] = ["目/*ジト目"] });
        var set1 = new SettingSet { Blinks = [eye] };
        var open = At(set1, 0);
        var shut = At(set1, 31);
        Check(V(open, "目/*通常目") && V(open, "!輪郭") && V(open, "腕") && !V(open, "目/*ジト目"), "開いた目のコマ: その連動差分はオン、閉じた目の連動差分はオフ");
        Check(V(shut, "目/*閉じ目") && !V(shut, "!輪郭"), "閉じた目のコマ: 開いた目の連動差分（「!」の要素）もオフになる（「!」ルールは見ない）");
        Check(!V(shut, "腕") && !V(shut, "腕/腕0"), "フォルダも連動差分にできる（フォルダごとオフ）");
        Check(V(shut, "目/*ジト目") && V(shut, "目/*閉じ目"), "閉じた目の連動差分（「*」の要素）がオン。「*」の排他は見ない");
        Check(open.Hash != shut.Hash, "表示の指紋が変わる");
        // 止まっているとき（対象がオフ）は触らない
        var jito = new LayerOverrides(); jito.Select["目"] = "目/*ジト目";
        var stop = At(set1, 31, [jito]);
        Check(V(stop, "!輪郭") && V(stop, "腕") && V(stop, "目/*ジト目"), "目パチが止まっているときは連動差分を触らない（PSD・アイテムの状態のまま）");
        // 同じ要素がどこかでオン・どこかでオフならオン
        var mouth = B("口/*口A", "口/*口A/開", "口/*口A/閉", new() { ["口/*口A/閉"] = ["!輪郭"] });
        var both = new SettingSet { Blinks = [eye, mouth] };
        Check(V(At(both, 31), "!輪郭"), "ほかの目パチでオンなら、オフにしない（どれか1つでもオンならオン）");
        // 連動差分のない目パチは今までどおり
        var plain = new SettingSet { Blinks = [B("目/*通常目", "目/*通常目", "目/*閉じ目", [])] };
        Check(V(At(plain, 31), "!輪郭") && V(At(plain, 31), "腕"), "連動差分がなければ今までどおり");
        // 保存
        var linkJson = System.Text.Json.JsonSerializer.Serialize(set1, SettingsJson.Compact);
        var back = System.Text.Json.JsonSerializer.Deserialize<SettingSet>(linkJson, SettingsJson.Compact)!;
        Check(back.Blinks[0].FrameLinks["目/*通常目"].SequenceEqual(["!輪郭", "腕"]), "連動差分の保存と読み込み");
        var old = System.Text.Json.JsonSerializer.Deserialize<SettingSet>("""{"Id":"x","Name":"旧","Blinks":[{"TargetKey":"t","Frames":["a","b"]}]}""", SettingsJson.Compact)!;
        Check(old.Blinks[0].FrameLinks.Count == 0, "連動差分のない古い設定セットは空として読む");
        var dup = set1.DuplicateAs("複製");
        Check(dup.Blinks[0].FrameLinks["目/*閉じ目"].SequenceEqual(["目/*ジト目"]) && !ReferenceEquals(dup.Blinks[0].FrameLinks, set1.Blinks[0].FrameLinks), "複製で連動差分もコピー");
    }

    Console.WriteLine("[母音口パク]");
    {
        const string OPEN = "口/*口A/開", HALF = "口/*口A/半", CLOSE = "口/*口A/閉";
        bool OnlyOf(VisibilityState st, string key) =>
            new[] { OPEN, HALF, CLOSE }.All(k => V(st, k) == (k == key));
        // 対象がフォルダ。あ＝開、い＝半、無音＝閉（う・え・おは未設定）
        var vw = new SettingSet { VowelLipSyncs = [new VowelLipSyncSetting { TargetKey = "口/*口A", A = OPEN, I = HALF, Silent = CLOSE }] };
        Check(OnlyOf(R(set: vw, vol: -1, vowel: Vowel.A), CLOSE), "セリフの外 → 無音の口");
        Check(OnlyOf(R(set: vw, vol: 0.2, vowel: Vowel.A), OPEN), "あ → あの口");
        Check(OnlyOf(R(set: vw, vol: 0.2, vowel: Vowel.I), HALF), "い → いの口");
        Check(OnlyOf(R(set: vw, vol: 0.2, vowel: Vowel.U), CLOSE), "未設定の母音（う） → 無音の口");
        Check(OnlyOf(R(set: vw, vol: 0.2, vowel: Vowel.Silent), CLOSE), "声があっても無音が届いたら無音の口");
        Check(OnlyOf(R(set: vw, vol: -1, mouth: MouthMode.AlwaysOpen), OPEN), "常に開く（対象がフォルダ） → あの口");
        Check(OnlyOf(R(set: vw, vol: 0.2, vowel: Vowel.A, mouth: MouthMode.AlwaysClosed), CLOSE), "常に閉じる → 無音の口");
        var vwNoSilent = new SettingSet { VowelLipSyncs = [new VowelLipSyncSetting { TargetKey = "口/*口A", A = OPEN, I = HALF }] };
        var stNs = StateResolver.Resolve(new StateInput { Psd = psd, Settings = vwNoSilent, VoiceVolume = 0.2, Vowel = Vowel.U, Fps = 30, TraceLip = true });
        var stNsBase = R();
        Check(new[] { OPEN, HALF, CLOSE }.All(k => V(stNs, k) == V(stNsBase, k)) && stNs.LipTrace![0].ShownKey == null,
            "対象がフォルダ・無音も未設定 → 口を切り替えない");

        // 対象がレイヤー（半）。あ＝開、無音＝閉
        var vwLayer = new SettingSet { VowelLipSyncs = [new VowelLipSyncSetting { TargetKey = HALF, A = OPEN, Silent = CLOSE }] };
        var halfOn = new LayerOverrides(); halfOn.Visible[HALF] = true;
        Check(OnlyOf(R(set: vwLayer, ov: [halfOn], vol: -1, mouth: MouthMode.AlwaysOpen), HALF), "常に開く（対象がレイヤー） → 対象のレイヤー");
        Check(OnlyOf(R(set: vwLayer, ov: [halfOn], vol: 0.2, vowel: Vowel.E), CLOSE), "対象がレイヤー: 未設定の母音 → 無音の口");
        Check(OnlyOf(R(set: vwLayer, ov: [halfOn], vol: 0.2, vowel: Vowel.A), OPEN), "対象がレイヤー: あ → あの口");
        Check(!V(R(set: vwLayer, vol: 0.2, vowel: Vowel.A), OPEN), "対象がオフなら動かない");
        var vwLayerNs = new SettingSet { VowelLipSyncs = [new VowelLipSyncSetting { TargetKey = HALF, A = OPEN }] };
        // 閉は設定に含まれないので、PSDの状態のまま（ここでは開と半だけを見る）
        bool HalfNotOpen(VisibilityState st) => V(st, HALF) && !V(st, OPEN);
        var halfOpenOn = new LayerOverrides(); halfOpenOn.Visible[HALF] = true; halfOpenOn.Visible[OPEN] = true;
        Check(HalfNotOpen(R(set: vwLayerNs, ov: [halfOpenOn], vol: 0.2, vowel: Vowel.E)), "対象がレイヤー・無音も未設定 → 対象のレイヤー");
        Check(HalfNotOpen(R(set: vwLayerNs, ov: [halfOpenOn], vol: -1)), "対象がレイヤー・無音も未設定・セリフの外 → 対象のレイヤー");

        // 音量の口パクとの関係（同じ対象に両方）
        var both = new SettingSet
        {
            LipSensitivityPercent = 50,
            LipSyncs = [new LipSyncSetting { TargetKey = "口/*口A", Frames = [OPEN, HALF, CLOSE] }],
            VowelLipSyncs = [new VowelLipSyncSetting { TargetKey = "口/*口A", A = OPEN, I = HALF, Silent = CLOSE }],
        };
        Check(OnlyOf(R(set: both, vol: 0.15, vowel: Vowel.I), OPEN), "両方あり・音量優先 → 音量の口パク（0.15 → 開）");
        Check(OnlyOf(R(set: both, vol: 0.15, vowel: Vowel.I, mouth: MouthMode.VowelPriority), HALF), "両方あり・母音優先 → 母音口パク（い → 半）");
        Check(OnlyOf(R(set: vw, vol: 0.2, vowel: Vowel.I, mouth: MouthMode.VolumePriority), HALF), "母音口パクだけ・音量優先 → 母音口パクを使う");
        Check(OnlyOf(R(set: lip, vol: 0.15, vowel: Vowel.I, mouth: MouthMode.VowelPriority), OPEN), "音量の口パクだけ・母音優先 → 音量の口パクを使う");
        Check(OnlyOf(R(set: both, vol: -1, mouth: MouthMode.AlwaysOpen), OPEN) && OnlyOf(R(set: both, vol: 0.2, vowel: Vowel.A, mouth: MouthMode.AlwaysClosed), CLOSE),
            "両方あり・常に開く／常に閉じる");
        Check(V(R(set: vw, ov: [o2], vol: 0.2, vowel: Vowel.A), "口/*口B") && !V(R(set: vw, ov: [o2], vol: 0.2, vowel: Vowel.A), OPEN), "対象が非表示なら動かない");

        // 対象が違っても、使う口が重なれば同じ口として扱う（あかねで、音量の口パクの対象＝開き、母音口パクの対象＝開き大 だった場合）
        {
            var na = new RuleOptions { Asterisk = false };
            var mixed = new SettingSet
            {
                LipSensitivityPercent = 50,
                LipSyncs = [new LipSyncSetting { TargetKey = "目/*通常目", Frames = ["目/*通常目", "目/*閉じ目"] }],
                VowelLipSyncs = [new VowelLipSyncSetting { TargetKey = "目/*ジト目", A = "目/*ジト目", Silent = "目/*閉じ目" }],
            };
            bool OnlyEye(VisibilityState st, string key) =>
                new[] { "目/*通常目", "目/*閉じ目", "目/*ジト目" }.All(k => V(st, k) == (k == key));
            var jitoOn = new LayerOverrides(); jitoOn.Visible["目/*ジト目"] = true; // 両方の対象をオンにする
            Check(OnlyEye(R(na, mixed, [jitoOn], 0.15, vowel: Vowel.A), "目/*通常目"), "口が重なる・両方オン・音量優先 → 音量の口パク（開）だけ");
            Check(OnlyEye(R(na, mixed, [jitoOn], 0.15, vowel: Vowel.A, mouth: MouthMode.VowelPriority), "目/*ジト目"), "口が重なる・両方オン・母音優先 → 母音口パク（あ）だけ");
            Check(OnlyEye(R(na, mixed, [jitoOn], -1, mouth: MouthMode.VowelPriority), "目/*閉じ目"), "口が重なる・両方オン・母音優先・セリフの外 → 無音の口");
            var tr = StateResolver.Resolve(new StateInput { Psd = psd, Rules = na, Settings = mixed, Overrides = [jitoOn], VoiceVolume = 0.15, Vowel = Vowel.A, Fps = 30, TraceLip = true }).LipTrace!;
            Check(tr.Count == 2 && tr[0].Active && tr[1].Yielded && !tr[1].Active, "譲ったほうは「止（優先する口パクあり）」として記録");
            // 片方の対象だけがオンなら、そちらを使う
            var hideNormal = new LayerOverrides(); hideNormal.Visible["目/*通常目"] = false; hideNormal.Visible["目/*閉じ目"] = false; hideNormal.Visible["目/*ジト目"] = true;
            Check(V(R(na, mixed, [hideNormal], 0.15, vowel: Vowel.A), "目/*ジト目"), "音量の口パクの対象がオフ・音量優先 → 母音口パクを使う");
            Check(OnlyEye(R(na, mixed, vol: 0.15, vowel: Vowel.A, mouth: MouthMode.VowelPriority), "目/*通常目"), "母音口パクの対象がオフ・母音優先 → 音量の口パクを使う");
        }

        // 止める条件（音量の口パクと同じ）: 目/*通常目 をあ、目/*閉じ目 を無音に見立てる
        var flatVowel = new SettingSet { VowelLipSyncs = [new VowelLipSyncSetting { TargetKey = "目/*通常目", A = "目/*通常目", Silent = "目/*閉じ目" }] };
        Check(V(R(set: flatVowel, vol: 0.2, vowel: Vowel.A), "目/*通常目"), "平らな口: あ → あの口");
        Check(V(R(set: flatVowel, ov: [selB], vol: 0.2, vowel: Vowel.A), "目/*閉じ目") && !V(R(set: flatVowel, ov: [selB], vol: 0.2, vowel: Vowel.A), "目/*通常目"),
            "無音の口を選ぶ（対象がオフ） → 止まる");
        Check(V(R(set: flatVowel, ov: [selB], vol: 0.2, vowel: Vowel.A, mouth: MouthMode.AlwaysOpen), "目/*閉じ目"), "対象がオフなら常に開くでも動かない");

        // 記録用の判定内容
        var trv = StateResolver.Resolve(new StateInput { Psd = psd, Settings = vw, VoiceVolume = 0.2, Vowel = Vowel.U, Fps = 30, TraceLip = true }).LipTrace;
        Check(trv != null && trv.Count == 1 && trv[0].IsVowel && trv[0].Active && trv[0].VowelUsed == Vowel.Silent && trv[0].ShownKey == CLOSE,
            "母音口パクの判定内容（未設定の母音 → 無音の欄を使った）");

        // 保存
        var oldJson = "{\"Id\":\"x\",\"Name\":\"旧\",\"LipSyncs\":[]}";
        var oldSet = System.Text.Json.JsonSerializer.Deserialize<SettingSet>(oldJson, SettingsJson.Compact)!;
        Check(oldSet.VowelLipSyncs.Count == 0, "母音口パクのない古い設定セットは空として読む");
        var dup = both.DuplicateAs("複製");
        Check(dup.VowelLipSyncs.Count == 1 && dup.VowelLipSyncs[0].I == HALF && !ReferenceEquals(dup.VowelLipSyncs[0], both.VowelLipSyncs[0]), "複製で母音口パクもコピー");
    }

    Console.WriteLine("[目パチ]");
    var fixedBlink = new BlinkSetting { Frames = ["a", "b", "c"], FrameLength = 2, RandomInterval = false, IntervalMinSeconds = 1 };
    int[] expect = [0, 0, 0, 1, 1, 2, 2, 1, 1, 0, 0];
    long[] frames = [0, 29, 30, 32, 33, 34, 35, 36, 37, 38, 59];
    bool okFixed = true;
    for (int i = 0; i < frames.Length; i++)
        okFixed &= StateResolver.BlinkFrameIndex(fixedBlink, frames[i], 30, 0) == expect[i];
    Check(okFixed, "固定1秒・1コマ2フレーム: 30フレーム目から 開→半→閉→半→開（v1.4.5）");
    var four = new BlinkSetting { Frames = ["0", "1", "2", "3"], FrameLength = 1, RandomInterval = false, IntervalMinSeconds = 1 };
    var seq4 = Enumerable.Range(30, 8).Select(f => StateResolver.BlinkFrameIndex(four, f, 30, 0)).ToArray();
    Check(seq4.SequenceEqual(new[] { 0, 1, 2, 3, 2, 1, 0, 0 }), $"4コマ: 0→1→2→3→2→1→0（{string.Join(",", seq4)}）");
    var four2 = Enumerable.Range(60, 8).Select(f => StateResolver.BlinkFrameIndex(four, f, 30, 0)).ToArray();
    Check(four2.SequenceEqual(seq4), "4コマ: 次のまばたきも同じ動き");
    var two = new BlinkSetting { Frames = ["0", "1"], FrameLength = 1, RandomInterval = false, IntervalMinSeconds = 1 };
    var seq2 = Enumerable.Range(30, 4).Select(f => StateResolver.BlinkFrameIndex(two, f, 30, 0)).ToArray();
    Check(seq2.SequenceEqual(new[] { 0, 1, 0, 0 }), $"2コマ: 今までどおり 開→閉→開（{string.Join(",", seq2)}）");
    var one = new BlinkSetting { Frames = ["0"], FrameLength = 1, RandomInterval = false, IntervalMinSeconds = 1 };
    Check(Enumerable.Range(0, 100).All(f => StateResolver.BlinkFrameIndex(one, f, 30, 0) == 0), "1コマ: いつも0");
    var rnd = new BlinkSetting { Frames = ["a", "b", "c"], FrameLength = 1 };
    var starts = new List<long>();
    for (long f = 0; f < 30 * 600; f++)
        if (StateResolver.BlinkFrameIndex(rnd, f, 30, 42) == 0 && StateResolver.BlinkFrameIndex(rnd, f + 1, 30, 42) != 0)
            starts.Add(f + 1);
    var gaps = starts.Zip(starts.Skip(1), (a, b) => b - a).ToList();
    Check(gaps.Count > 250 && gaps.All(g => g >= 30 && g <= 60), $"ランダム1〜2秒: 間隔が30〜60フレーム（{gaps.Count}回, {gaps.Min()}〜{gaps.Max()}）");
    bool same = Enumerable.Range(0, 3000).All(f => StateResolver.BlinkFrameIndex(rnd, f, 30, 42) == StateResolver.BlinkFrameIndex(rnd, f, 30, 42));
    bool differs = Enumerable.Range(0, 3000).Any(f => StateResolver.BlinkFrameIndex(rnd, f, 30, 42) != StateResolver.BlinkFrameIndex(rnd, f, 30, 7));
    Check(same && differs, "同じ種なら同じ、種が違えばずれる");

    Console.WriteLine("[ツリーでの編集]");
    var none = new HashSet<string>();
    var e1 = OverridesEditor.SetVisible(new LayerOverrides(), psd, psd.ByKey["目/*ジト目"], true, new RuleOptions(), none);
    Check(e1.Select.TryGetValue("目", out var sel1) && sel1 == "目/*ジト目" && e1.Visible.Count == 0, "「*」要素のチェックは選択として記録");
    var s1e = R(ov: [e1]);
    Check(V(s1e, "目/*ジト目") && !V(s1e, "目/*通常目"), "選択が反映される");
    var e2 = OverridesEditor.SetVisible(e1, psd, psd.ByKey["目/*ジト目"], false, new RuleOptions(), none);
    Check(!e2.Select.ContainsKey("目") && e2.Visible["目/*ジト目"] == false, "外すと選択が消えて非表示が記録される");
    var e3 = OverridesEditor.SetVisible(new LayerOverrides(), psd, psd.ByKey["重複"], false, new RuleOptions(), none);
    Check(!V(R(ov: [e3]), "重複") && V(R(ov: [e3]), "重複#1"), "通常レイヤーの非表示");
    var e4 = OverridesEditor.SelectIndex(new LayerOverrides(), psd, "腕", 2);
    var s4 = R(set: slider, ov: [e4]);
    Check(e4.Select["腕"] == "腕/腕2" && V(s4, "腕/腕2") && !V(s4, "腕/腕0"), "スライダー2 = 上から3番目");
    Check(OverridesEditor.SelectedIndex(psd, R(set: slider, ov: [OverridesEditor.SelectIndex(new LayerOverrides(), psd, "腕", 1)]), "腕") == 1, "スライダーの番号の往復");

    Console.WriteLine("[中クリック（それ1つだけ）]");
    {
        var noFlip = new HashSet<int>();
        LayerOverrides? Solo(LayerOverrides cur, string key, RuleOptions? rules = null, SettingSet? set = null)
        {
            rules ??= new RuleOptions();
            var st = StateResolver.Resolve(new StateInput { Psd = psd, Rules = rules, Settings = set, Overrides = [cur] });
            return OverridesEditor.Solo(cur, psd, psd.ByKey[key], rules, set?.SliderGroups ?? [], noFlip, st.Visible);
        }
        bool Own(LayerOverrides o, string key, RuleOptions? rules = null, SettingSet? set = null) =>
            StateResolver.Resolve(new StateInput { Psd = psd, Rules = rules ?? new RuleOptions(), Settings = set, Overrides = [o] }).Visible[psd.ByKey[key].Index];

        var solo1 = Solo(new LayerOverrides(), "重複")!;
        Check(Own(solo1, "重複") && !Own(solo1, "重複#1") && !Own(solo1, "目") && !Own(solo1, "口") && !Own(solo1, "腕"), "同じ階層のほかの要素（フォルダも）をオフ");
        Check(Own(solo1, "!輪郭") && Own(solo1, "!体"), "「!」ルールがオンなら「!」の要素は表示のまま");
        Check(Solo(solo1, "重複") == null, "すでにそれ1つだけなら何もしない");
        var solo2 = Solo(new LayerOverrides(), "目/*ジト目")!;
        Check(Own(solo2, "目/*ジト目") && !Own(solo2, "目/*通常目") && !Own(solo2, "目/*閉じ目") && solo2.Select.ContainsKey("目"), "「*」のグループでは選択として記録");
        var solo3 = Solo(new LayerOverrides(), "口/*口A/半")!;
        Check(Own(solo3, "口/*口A/半") && !Own(solo3, "口/*口A/開") && !Own(solo3, "口/*口A/閉") && Own(solo3, "口/*口A"), "フォルダの中でも同じ。親フォルダは変えない");
        var hideMouth = new LayerOverrides(); hideMouth.Visible["口"] = false;
        var solo4 = Solo(hideMouth, "口/*口A/開")!;
        Check(Own(solo4, "口/*口A/開") && !Own(solo4, "口") && !V(R(ov: [solo4]), "口/*口A/開"), "親フォルダが非表示ならそのまま（見えないまま）");
        var sl = new SettingSet { SliderGroups = ["腕"] };
        var solo5 = Solo(new LayerOverrides(), "腕/腕2", set: sl)!;
        Check(Own(solo5, "腕/腕2", set: sl) && !Own(solo5, "腕/腕0", set: sl) && !Own(solo5, "腕/腕1", set: sl), "スライダー化したフォルダでは、その1つを選ぶのと同じ");
        var noBang = new RuleOptions { Exclamation = false };
        var solo6 = Solo(new LayerOverrides(), "重複", noBang)!;
        Check(!Own(solo6, "!輪郭", noBang), "「!」ルールがオフなら「!」の要素もオフ");
    }

    Console.WriteLine("[表示中の要素を上下にずらす]");
    {
        var noFlip = new HashSet<int>();
        VisibilityState St(LayerOverrides o, RuleOptions rules, SettingSet? set) =>
            StateResolver.Resolve(new StateInput { Psd = psd, Rules = rules, Settings = set, Overrides = [o] });
        LayerOverrides? Shift(LayerOverrides cur, string key, bool up, RuleOptions? rules = null, SettingSet? set = null) =>
            OverridesEditor.Shift(cur, psd, psd.ByKey[key], up, rules ?? new RuleOptions(), set?.SliderGroups ?? [], noFlip, St(cur, rules ?? new RuleOptions(), set).Visible);
        string Pattern(LayerOverrides o, string group, RuleOptions? rules = null, SettingSet? set = null) =>
            string.Concat((group.Length == 0 ? psd.Roots : psd.ByKey[group].Children).Select(l => St(o, rules ?? new RuleOptions(), set).Visible[l.Index] ? '1' : '0'));

        var arm = new LayerOverrides();
        arm.Visible["腕/腕0"] = true; arm.Visible["腕/腕1"] = true; arm.Visible["腕/腕2"] = false;
        var down = Shift(arm, "腕/腕2", false)!;
        Check(Pattern(arm, "腕") == "110" && Pattern(down, "腕") == "011", "複数の要素をまとめて下にずらす");
        Check(Shift(down, "腕/腕0", false) == null, "一番下が表示中なら、それより下にはずらさない");
        Check(Pattern(Shift(down, "腕/腕0", true)!, "腕") == "110", "上にずらすと元に戻る");
        Check(Shift(arm, "腕/腕0", true) == null, "一番上が表示中なら、それより上にはずらさない");
        var hidden = new LayerOverrides();
        foreach (var c in psd.ByKey["腕"].Children) hidden.Visible[c.Key] = false;
        Check(Shift(hidden, "腕/腕0", false) == null, "表示中の要素がなければ何もしない");

        var sl = new SettingSet { SliderGroups = ["腕"] };
        var pick = OverridesEditor.SelectIndex(new LayerOverrides(), psd, "腕", 0);
        var slid = Shift(pick, "腕/腕0", false, set: sl)!;
        Check(slid.Select["腕"] == "腕/腕1" && Pattern(slid, "腕", set: sl) == "010", "スライダー化したフォルダでは、選択を隣に移す");
        Check(Pattern(Shift(pick, "腕/腕0", false)!, "腕") == string.Concat("0", Pattern(pick, "腕").AsSpan(0, 2)), "スライダー化を解除したあとに残った選択があっても、ずらせる");

        var eyes = psd.ByKey["目"].Children.Where(c => c.Name.StartsWith('*')).ToList();
        var eye0 = OverridesEditor.SetVisible(new LayerOverrides(), psd, eyes[0], true, new RuleOptions(), none);
        var eye1 = Shift(eye0, eyes[0].Key, false)!;
        Check(eye1.Select["目"] == eyes[1].Key && Shift(eye0, eyes[0].Key, true) == null, "「*」のグループでは、選択を隣に移す");

        var root = new LayerOverrides();
        foreach (var r in psd.Roots.Where(r => !r.Name.StartsWith('!') && !r.Name.StartsWith('*'))) root.Visible[r.Key] = false;
        var free = psd.Roots.Where(r => !r.Name.StartsWith('!') && !r.Name.StartsWith('*')).ToList();
        root.Visible[free[0].Key] = true;
        var moved = Shift(root, free[0].Key, false)!;
        var after = St(moved, new RuleOptions(), null).Visible;
        Check(free.Select((r, i) => after[r.Index] == (i == 1)).All(x => x)
            && psd.Roots.Where(r => r.Name.StartsWith('!')).All(r => after[r.Index]), "「!」の要素は飛ばし、表示のまま");
    }

    Console.WriteLine("[サムネイル]");
    var big = psd.All.First(l => l.HasPixels);
    var px = psd.DecodeBgra(big);
    var th = FastPsd.Core.Thumbnails.ThumbnailCache.Downscale(px, big.Width, big.Height, 4);
    PsdFile.ReturnBuffer(px);
    Check(th.Width == 4 && th.Height == 4 && th.Bgra[3] == 255, "縮小（8x8 → 4x4、不透明のまま）");
    var thumbDir = Path.Combine(Path.GetTempPath(), "fastpsd-thumbs-" + Guid.NewGuid().ToString("N"));
    FastPsd.Core.Thumbnails.ThumbnailCache.Directory = thumbDir;
    var savedFallbacks = FastPsd.Core.Thumbnails.ThumbnailCache.FallbackDirectories.ToList();
    FastPsd.Core.Thumbnails.ThumbnailCache.FallbackDirectories.Clear(); // 実際の図形側のキャッシュを読まないように
    try
    {
        var key = FastPsd.Core.Thumbnails.ThumbnailCache.ContentKey(rulesPath);
        var built = FastPsd.Core.Thumbnails.ThumbnailCache.Build(psd, 2, null, CancellationToken.None);
        FastPsd.Core.Thumbnails.ThumbnailCache.Save(key, built);
        var loaded = FastPsd.Core.Thumbnails.ThumbnailCache.TryLoad(key);
        Check(loaded != null && loaded.Count == built.Count && loaded.All(kv => kv.Value.Bgra.SequenceEqual(built[kv.Key].Bgra)), $"キャッシュの保存と読み込み（{built.Count}枚）");
        Check(FastPsd.Core.Thumbnails.ThumbnailCache.Clear() > 0 && FastPsd.Core.Thumbnails.ThumbnailCache.TryLoad(key) == null, "キャッシュの削除");

        // 高速PSD図形のキャッシュ（同じ形式）にあれば、それを読む。図形側のファイルには書き込まない
        var otherDir = thumbDir + "-shape";
        FastPsd.Core.Thumbnails.ThumbnailCache.Directory = otherDir;
        FastPsd.Core.Thumbnails.ThumbnailCache.Save(key, built);
        var otherFile = Directory.GetFiles(otherDir).Single();
        var stamp = File.GetLastWriteTimeUtc(otherFile);
        var bytesBefore = File.ReadAllBytes(otherFile);
        FastPsd.Core.Thumbnails.ThumbnailCache.Directory = thumbDir;
        FastPsd.Core.Thumbnails.ThumbnailCache.FallbackDirectories.Add(otherDir);
        var fromOther = FastPsd.Core.Thumbnails.ThumbnailCache.TryLoad(key);
        Check(fromOther != null && fromOther.Count == built.Count, "図形側のキャッシュにあれば読み込む");
        Check(File.GetLastWriteTimeUtc(otherFile) == stamp && File.ReadAllBytes(otherFile).SequenceEqual(bytesBefore), "図形側のファイルは変更しない");
        Check(!Directory.Exists(thumbDir) || Directory.GetFiles(thumbDir).Length == 0, "図形側から読んだときは、こちらのキャッシュに書き込まない");
        try { Directory.Delete(otherDir, true); } catch { }
    }
    finally
    {
        try { Directory.Delete(thumbDir, true); } catch { }
        FastPsd.Core.Thumbnails.ThumbnailCache.FallbackDirectories.Clear();
        FastPsd.Core.Thumbnails.ThumbnailCache.FallbackDirectories.AddRange(savedFallbacks);
    }

    Console.WriteLine("[標準から取り込み]");
    {
        string Id(string key) { var l = psd.ByKey[key]; return l.LayerId is uint id ? $"i{id}" : $"n{l.RecordIndex}"; }
        // 標準のパス: "\u001c名前\u001d同名の何番目か" を上から並べたもの
        string PathOf(string key)
        {
            var l = psd.ByKey[key];
            var parts = new List<string>();
            for (var x = l; x != null; x = x.Parent)
            {
                var sib = x.Parent?.Children ?? psd.Roots;
                parts.Insert(0, $"\u001c{x.Name}\u001d{sib.TakeWhile(s => s != x).Count(s => s.Name == x.Name)}");
            }
            return string.Concat(parts);
        }
        static string J(string v) => System.Text.Json.JsonSerializer.Serialize(v); // JSON の文字列（\u001c などをエスケープ）
        var baseVis = StateResolver.Resolve(new StateInput { Psd = psd, Rules = new RuleOptions { Asterisk = false, Exclamation = false } });
        // プリセット: 保存状態から 目/*通常目 → 目/*ジト目 に変えたもの（全部の表示要素を並べる）
        var shownKeys = psd.All.Where(l => baseVis.Visible[l.Index]).Select(l => l.Key).Where(k => k != "目/*通常目" && k != "目/*閉じ目").Append("目/*ジト目").ToList();
        var presetLayers = string.Join(",", shownKeys.Select(k => $"\"{Id(k)}\""));
        var stdJson = $$"""
        {
          "Presets": [
            { "Name": "ジト目", "Layers": [{{presetLayers}}] },
            { "Name": "ジト目", "Layers": [{{presetLayers}}, "n99999"] }
          ],
          "MouthAnimations": [
            { "Layers": ["n99998", "n99997"], "LayerPaths": [{{J(PathOf("口/*口A/開"))}}, {{J(PathOf("口/*口A/閉"))}}] }
          ],
          "MouthVowelAnimations": [
            { "Key": "{{Id("口/*口A")}}", "A": "{{Id("口/*口A/開")}}", "I": "{{Id("口/*口A/半")}}", "Silence": "{{Id("口/*口A/閉")}}", "U": "n99999" }
          ],
          "EyeAnimations": [
            { "Layers": ["{{Id("目/*通常目")}}", "{{Id("目/*閉じ目")}}"], "Offset": 0, "Interval": 0 },
            { "Layers": ["{{Id("目/*ジト目")}}", "{{Id("目/*閉じ目")}}", "{{Id("目/*通常目")}}"], "Offset": 1.5, "Interval": 3 }
          ]
        }
        """;
        var imp = StandardImport.Import(psd, stdJson, "取り込み");
        var ps = imp.Set.Presets;
        Check(ps.Count == 2 && ps[0].Name == "ジト目" && ps[1].Name == "ジト目 (2)" && !ps[0].Favorite, "プリセット: 同じ名前は (2) を付ける");
        var pst = StateResolver.Resolve(new StateInput { Psd = psd, Overrides = [ps[0].Overrides] });
        Check(V(pst, "目/*ジト目") && !V(pst, "目/*通常目") && !V(pst, "目/*閉じ目") && ps[0].Overrides.Visible.Count == 4, $"プリセット: 保存状態との差に変換（差分{ps[0].Overrides.Visible.Count}件）");
        // このプリセットは「!体」「!輪郭」を表示していない（保存状態で非表示）→「!」ルールがオンだと隠せないことを知らせる
        Check(imp.HidesExclamation.Count == 2 && imp.HidesExclamation[0].Elements.Contains("!輪郭"), "「!」の要素を隠しているプリセットを知らせる");
        Check(ps[0].ExclamationRule == false && ps[0].AsteriskRule == null, "「!」の要素を隠すプリセットは、選んだときに「!」ルールをオフにする");
        var rt = System.Text.Json.JsonSerializer.Deserialize<Preset>(System.Text.Json.JsonSerializer.Serialize(new Preset { Name = "x" }, SettingsJson.Compact), SettingsJson.Compact)!;
        Check(rt.ExclamationRule == null && !System.Text.Json.JsonSerializer.Serialize(new Preset { Name = "x" }, SettingsJson.Compact).Contains("Rule"), "ルールの指定がないプリセットは、ファイルに書かない");
        Check(StandardImport.Summary(imp).Contains("「!」ルールをオフにします"), "結果の説明に、ルールを変えることを書く");
        Check(imp.Skipped.Any(x => x.Contains("ジト目 (2)")) && imp.Skipped.Any(x => x.Contains("U の要素")), "見つからない要素は飛ばして知らせる");
        Check(imp.Set.LipSyncs.Count == 1 && imp.Set.LipSyncs[0].TargetKey == "口/*口A/開" && imp.Set.LipSyncs[0].Frames.SequenceEqual(["口/*口A/開", "口/*口A/閉"]),
            "口パク: パスで探す（IDが見つからなくても）。先頭がキー、並びは開→閉のまま");
        var vw = imp.Set.VowelLipSyncs.SingleOrDefault();
        Check(vw != null && vw.TargetKey == "口/*口A" && vw.A == "口/*口A/開" && vw.I == "口/*口A/半" && vw.Silent == "口/*口A/閉" && vw.U == "", "母音口パク: キーと各母音の口（Silence → 無音）");
        var b0 = imp.Set.Blinks[0]; var b1 = imp.Set.Blinks[1];
        Check(b0.TargetKey == "目/*通常目" && b0.RandomInterval && b0.IntervalMinSeconds == 5 && b0.IntervalMaxSeconds == 10 && b0.FrameLength == 9, "目パチ: 間隔0 → ランダム5〜10秒、2コマ → 1コマ9フレーム");
        Check(!b1.RandomInterval && b1.IntervalMinSeconds == 3 && b1.FrameLength == 6, "目パチ: 間隔3秒 → 固定、3コマ → 1コマ6フレーム");
        Check(imp.Set.LipSensitivityPercent == 100, "口パクの感度は 100%");
        Check(StandardImport.Summary(imp).Contains("プリセット 2件 / 口パク 1件 / 母音口パク 1件 / 目パチ 2件"), "結果の説明");
    }

    Console.WriteLine("[合成の範囲]");
    var bplan = RenderPlanner.Build(psd, R());
    var bb = bplan.ContentBounds(psd.Width, psd.Height);
    int el = bplan.Layers.Min(l => l.Left), er = bplan.Layers.Max(l => l.Right);
    Check(bb.Left == el && bb.Width == er - el && bb.Height > 0, $"表示中のレイヤーを囲む範囲（{bb.Left},{bb.Top} {bb.Width}x{bb.Height}）");
    Check(new RenderPlan().ContentBounds(64, 64).Width == 0, "描くものがなければ大きさ0");
    var outside = new RenderPlan(); outside.Layers.Add(new PsdLayer { Left = -10, Top = -5, Right = 100, Bottom = 30 });
    Check(outside.ContentBounds(64, 64) == (0, 0, 64, 30), "キャンバスの外は切り取る");

    Console.WriteLine("[展開の SIMD]");
    {
        int n = 256 * 256 + 7;
        var rr = new byte[n]; var gg = new byte[n]; var bb2 = new byte[n]; var aa = new byte[n];
        var rnd2 = new Random(1);
        for (int i = 0; i < n; i++) { rr[i] = (byte)(i & 255); aa[i] = (byte)((i >> 8) & 255); gg[i] = (byte)rnd2.Next(256); bb2[i] = (byte)rnd2.Next(256); }
        foreach (bool hasA in new[] { true, false })
        {
            var d = new byte[n * 4];
            PixelOps.InterleavePremultiply(rr, gg, bb2, aa, hasA, d, n);
            bool okAll = true;
            for (int i = 0; i < n && okAll; i++)
            {
                int a2 = hasA ? aa[i] : 255;
                okAll = d[i * 4] == (byte)((bb2[i] * a2 + 127) / 255) && d[i * 4 + 1] == (byte)((gg[i] * a2 + 127) / 255)
                     && d[i * 4 + 2] == (byte)((rr[i] * a2 + 127) / 255) && d[i * 4 + 3] == a2;
            }
            Check(okAll, $"全ての色×透明度の組で従来の計算と一致（透明度{(hasA ? "あり" : "なし")}）");
        }
    }

    Console.WriteLine("[設定ファイル]");
    var tmpPsd = Path.Combine(Path.GetTempPath(), $"fastpsd-test-{Guid.NewGuid():N}.psd");
    try
    {
        Check(SettingsFile.PathFor(tmpPsd).EndsWith("-ymmfastpsd.json"), "ファイル名の接尾辞");
        SettingsStore.Update(tmpPsd, f => f.SettingSets.Add(new SettingSet { Name = "A" }));
        SettingsStore.Update(tmpPsd, f => f.SettingSets.Add(f.SettingSets[0].DuplicateAs("B")));
        var (file, _) = SettingsStore.Get(tmpPsd);
        Check(file.SettingSets.Count == 2 && file.SettingSets[0].Id != file.SettingSets[1].Id, "複製は別IDの設定セットになる");
        Check(SettingsFile.Load(tmpPsd).SettingSets.Count == 2, "ディスクに保存されている");
        File.WriteAllText(SettingsFile.PathFor(tmpPsd), """{"Version":1,"SettingSets":[{"Id":"x","Name":"old","LipSyncs":[{"TargetKey":"t","Frames":["閉","半","開"]}]}]}""");
        var migrated = SettingsFile.Load(tmpPsd);
        Check(migrated.Version == SettingsFile.CurrentVersion && migrated.SettingSets[0].LipSyncs[0].Frames.SequenceEqual(["開", "半", "閉"]), "旧形式（閉→開）の口パクは開→閉に並べ替えて読む");
        Check(migrated.SettingSets[0].LipSensitivityPercent == 50, "旧形式で感度がない → 旧の既定 0.2 と同じ 50%");
        File.WriteAllText(SettingsFile.PathFor(tmpPsd), """{"Version":2,"SettingSets":[{"Id":"a","Name":"a","LipSensitivity":0.2},{"Id":"b","Name":"b","LipSensitivity":0.9}]}""");
        var v2 = SettingsFile.Load(tmpPsd);
        Check(v2.SettingSets[0].LipSensitivityPercent == 50 && v2.SettingSets[1].LipSensitivityPercent == 11.1, "v0.1.0 の感度を % に換算（0.2 → 50%、0.9 → 11.1%）");
        v2.Save(tmpPsd);
        var saved = File.ReadAllText(SettingsFile.PathFor(tmpPsd));
        Check(!saved.Contains("\"LipSensitivity\"") && saved.Contains("LipSensitivityPercent") && SettingsFile.Load(tmpPsd).SettingSets[1].LipSensitivityPercent == 11.1, "換算後は新しい形式だけで保存し、読み直しても変わらない");
        Check(new SettingSet().LipSensitivityPercent == 100, "新しい設定セットの感度は 100%");

        // お気に入り（v0.1.4）
        var fav = new SettingSet { Presets = [new Preset { Name = "A" }, new Preset { Name = "B" }, new Preset { Name = "C" }, new Preset { Name = "D" }] };
        Check(string.Concat(fav.PresetsInDisplayOrder().Select(p => p.Name)) == "ABCD", "お気に入りなし → 保存した順");
        Check(fav.ToggleFavorite("C") == true && fav.ToggleFavorite("B") == true, "お気に入りにする");
        Check(string.Concat(fav.PresetsInDisplayOrder().Select(p => p.Name)) == "BCAD", "お気に入りが上、それぞれの中は保存した順");
        Check(fav.ToggleFavorite("C") == false && string.Concat(fav.PresetsInDisplayOrder().Select(p => p.Name)) == "BACD", "お気に入りを外すと元の位置に戻る");
        Check(fav.ToggleFavorite("なし") == null, "ないプリセットは何もしない");
        Check(string.Concat(fav.Presets.Select(p => p.Name)) == "ABCD", "保存の順番そのものは変えない");
        File.WriteAllText(SettingsFile.PathFor(tmpPsd), """{"Version":3,"SettingSets":[{"Id":"f","Name":"f","Presets":[{"Name":"old","Overrides":{"Visible":{},"Select":{}}}]}]}""");
        var favFile = SettingsFile.Load(tmpPsd);
        Check(!favFile.SettingSets[0].Presets[0].Favorite, "v0.1.3 以前のファイルはお気に入りなしとして読む");
        favFile.SettingSets[0].Presets[0].Favorite = true;
        favFile.Save(tmpPsd);
        Check(SettingsFile.Load(tmpPsd).SettingSets[0].Presets[0].Favorite, "お気に入りはファイルに保存される");
        Check(favFile.SettingSets[0].DuplicateAs("複製").Presets[0].Favorite, "設定セットを複製してもお気に入りは引き継ぐ");

        // スライダーの差分のお気に入り（v1.2.0）
        Check(favFile.SettingSets[0].SliderFavorites.Count == 0, "v1.1.2 以前のファイルは、スライダーの差分のお気に入りなしとして読む");
        Check(favFile.SettingSets[0].ToggleSliderFavorite("目/開き") && favFile.SettingSets[0].SliderFavorites.SequenceEqual(["目/開き"]), "スライダーの差分をお気に入りにする");
        favFile.Save(tmpPsd);
        Check(SettingsFile.Load(tmpPsd).SettingSets[0].SliderFavorites.SequenceEqual(["目/開き"]), "スライダーの差分のお気に入りはファイルに保存される");
        Check(favFile.SettingSets[0].DuplicateAs("複製2").SliderFavorites.SequenceEqual(["目/開き"]), "設定セットを複製してもスライダーの差分のお気に入りは引き継ぐ");
        Check(!favFile.SettingSets[0].ToggleSliderFavorite("目/開き") && favFile.SettingSets[0].SliderFavorites.Count == 0, "もう一度押すとお気に入りを外す");
    }
    finally { try { File.Delete(SettingsFile.PathFor(tmpPsd)); } catch { } }
}

// ---- 表情の選び方（v1.4.0。「表情を変更」「表情を継続」。FaceSelection） ----
{
    Console.WriteLine("[表情を変更・表情を継続]");
    // 今の時刻のアイテム：「表情を変更」オンのうち一番手前（レイヤー番号が大きい。同じなら後のもの）
    Check(FaceSelection.PickActive(new[] { ("a", 1, true), ("b", 3, true), ("c", 5, false) }) == "b", "表情を変更オンのうち一番手前（オフは見ない）");
    Check(FaceSelection.PickActive(new[] { ("a", 2, true), ("b", 2, true) }) == "b", "同じレイヤーなら後のもの（v1.3.1 までと同じ）");
    Check(FaceSelection.PickActive(new[] { ("a", 1, false) }) == null, "表情を変更オンがなければ null（立ち絵アイテムの表情）");

    FaceCandidate<string> F(string name, long start, long end, bool change = true, bool keep = false, int layer = 1) => new(name, layer, start, end, change, keep);
    // 立ち絵アイテムは 0 から。X: 0〜50 継続オン
    var x = F("X", 0, 50, keep: true);
    Check(FaceSelection.PickContinued(new[] { x }, 0, 60) == "X", "終わった後も継続オンなら続く");
    Check(FaceSelection.PickContinued(new[] { x }, 0, 50) == "X", "終わった瞬間（終わりのフレーム）から続く");
    Check(FaceSelection.PickContinued(new[] { x }, 0, 40) == null, "まだ終わっていないアイテムは継続の候補にしない（今のアイテムとして扱う）");
    Check(FaceSelection.PickContinued(new[] { F("X", 0, 50) }, 0, 60) == null, "継続オフなら続かない");
    // 次の「表情を変更」オンのアイテムが終わったら、そちらで判断する
    Check(FaceSelection.PickContinued(new[] { x, F("Y", 70, 80) }, 0, 90) == null, "次の表情（継続オフ）が終わったら、立ち絵アイテムの表情に戻る");
    Check(FaceSelection.PickContinued(new[] { x, F("Y", 70, 80, keep: true) }, 0, 90) == "Y", "次の表情も継続オンなら、そちらが続く");
    Check(FaceSelection.PickContinued(new[] { x, F("Y", 70, 80) }, 0, 65) == "X", "次の表情が来る前は X が続く");
    // 2A：「表情を変更」オフのアイテムは継続を止めない
    Check(FaceSelection.PickContinued(new[] { x, F("V", 55, 65, change: false) }, 0, 70) == "X", "表情を変更オフのアイテム（ふつうのボイス）が終わっても X が続く");
    // 5A：重なっていたら、最後に終わったもの
    Check(FaceSelection.PickContinued(new[] { x, F("Y", 30, 40) }, 0, 60) == "X", "重なり：最後に終わった X（継続オン）が続く");
    Check(FaceSelection.PickContinued(new[] { x, F("Y", 30, 55) }, 0, 60) == null, "重なり：最後に終わった Y が継続オフなら続かない");
    Check(FaceSelection.PickContinued(new[] { F("A", 0, 50, keep: true, layer: 1), F("B", 10, 50, layer: 2) }, 0, 60) == null, "同時に終わったら一番手前（B）で判断");
    Check(FaceSelection.PickContinued(new[] { F("A", 0, 50, layer: 2), F("B", 10, 50, keep: true, layer: 1) }, 0, 60) == null, "同時に終わったら一番手前（A・継続オフ）で判断");
    // 4A：同じ立ち絵アイテムの中だけ
    Check(FaceSelection.PickContinued(new[] { F("P", 0, 100, keep: true) }, 100, 120) == null, "立ち絵アイテムが始まる前に終わったアイテムは継続しない");
    Check(FaceSelection.PickContinued(new[] { F("P", 0, 110, keep: true) }, 100, 120) == "P", "立ち絵アイテムの途中で終わったアイテムは継続する（始まりは前でもよい）");
}

// ---- 「:flip」ルール（rules.psd と同じフォルダの flip.psd。make_flip_psd.py で作る） ----
var flipPath = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(rulesPath)) ?? ".", "flip.psd");
if (File.Exists(flipPath))
{
    using var fp = PsdFile.Open(flipPath);
    Console.WriteLine("[「:flip」ルール]");
    VisibilityState F(FlipMode mode, bool rule = true, LayerOverrides? ov = null, SettingSet? set = null, double vol = -1) =>
        StateResolver.Resolve(new StateInput
        {
            Psd = fp, Rules = new RuleOptions { Flip = rule }, Flip = mode, Settings = set,
            Overrides = ov == null ? [] : [ov], VoiceVolume = vol, Fps = 30,
        });
    bool FV(VisibilityState st, string key) => st.EffectiveVisible[fp.ByKey[key].Index];

    Check(FlipMap.ParseTokens("体:flipx:flipy") == ("体", true, true, false) && FlipMap.ParseTokens("a:b:flipxy") == ("a:b", false, false, true)
          && FlipMap.ParseTokens("目") == ("目", false, false, false), "名前の末尾の読み取り");
    var map = FlipMap.For(fp);
    Check(map.Pairs.Count == 6 && !map.Flipped.Contains(fp.ByKey["孤立:flipx"].Index), $"対応づけ（{map.Pairs.Count}組。相手のない「孤立:flipx」は普通の要素）");

    var n0 = F(FlipMode.None);
    Check(FV(n0, "服/上") && !FV(n0, "服/上:flipx") && FV(n0, "!丸") && !FV(n0, "!丸:flipx"), "反転なし: 反転用は非表示（「!」で始まっていても）");
    Check(FV(n0, "孤立:flipx"), "反転なし: 相手のない「:flipx」は普通に表示");
    Check(FV(n0, "保存反転") && !FV(n0, "保存反転:flipx"), "保存時に反転用だけが表示 → 通常用に移す");

    var x = F(FlipMode.X);
    Check(!FV(x, "服/上") && FV(x, "服/上:flipx") && FV(x, "服/上:flipx/柄A") && !FV(x, "服/上:flipx/柄B"), "左右反転: フォルダを入れ替え、中身のオン・オフも写す");
    Check(!FV(x, "!丸") && FV(x, "!丸:flipx"), "左右反転: 「!」の要素も入れ替える");
    Check(!FV(x, "顔") && FV(x, "顔:flipx:flipy") && !FV(x, "顔:flipxy"), "左右反転: 「:flipx:flipy」を使う");
    Check(FV(x, "保存反転:flipx") && !FV(x, "保存反転"), "左右反転: 保存時に反転用だった要素も反転用で出る");
    Check(x.BeforeFlip != null && x.BeforeFlip[fp.ByKey["服/上"].Index] && x.Hash != n0.Hash, "入れ替えの前の状態を残す（レイヤー欄用）");
    var y = F(FlipMode.Y);
    Check(FV(y, "顔:flipx:flipy") && !FV(y, "顔") && FV(y, "服/上") && !FV(y, "服/上:flipx"), "上下反転: 「:flipy」のある要素だけ入れ替える");
    var xy = F(FlipMode.XY);
    Check(FV(xy, "顔:flipxy") && !FV(xy, "顔:flipx:flipy") && !FV(xy, "顔") && FV(xy, "服/上"), "上下左右反転: 「:flipxy」だけを使う");

    var ovB = new LayerOverrides(); ovB.Visible["服/上/柄B"] = true; ovB.Visible["服/上:flipx"] = true;
    var xb = F(FlipMode.X, ov: ovB);
    Check(FV(xb, "服/上:flipx/柄B") && FV(xb, "服/上:flipx/柄A"), "通常用で変えた中身が反転用に写る（反転用への上書きは無視）");
    Check(!FV(F(FlipMode.None, ov: ovB), "服/上:flipx"), "反転なしなら、反転用を上書きしても表示しない");
    var hideUp = new LayerOverrides(); hideUp.Visible["服/上"] = false;
    Check(!FV(F(FlipMode.X, ov: hideUp), "服/上") && !FV(F(FlipMode.X, ov: hideUp), "服/上:flipx"), "通常用が非表示なら反転用も出さない");

    var off = F(FlipMode.X, rule: false);
    Check(FV(off, "服/上") && !FV(off, "服/上:flipx") && FV(off, "!丸:flipx") && FV(off, "!丸"), "ルールがオフ: 入れ替えず、反転用も普通の要素（「!」で表示）");

    // 口パクのあとで入れ替える
    var lipSet = new SettingSet { LipSensitivityPercent = 100, LipSyncs = [new LipSyncSetting { TargetKey = "口", Frames = ["口/開", "口/閉"] }] };
    var lx = F(FlipMode.X, set: lipSet, vol: 0.2);
    Check(!FV(lx, "口") && FV(lx, "口:flipx") && FV(lx, "口:flipx/開") && !FV(lx, "口:flipx/閉"), "左右反転でも口パクが動く（反転用の口に写る）");
    var lx0 = F(FlipMode.X, set: lipSet, vol: -1);
    Check(FV(lx0, "口:flipx/閉") && !FV(lx0, "口:flipx/開"), "左右反転・声なし → 反転用の閉じた口");
}

// ---- 口パク・目パチのコマを別のフォルダから持ってくる（v1.3.1。make_frames_psd.py で作る frames.psd） ----
var framesPath = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(rulesPath)) ?? ".", "frames.psd");
if (File.Exists(framesPath))
{
    using var fr = PsdFile.Open(framesPath);
    Console.WriteLine("[別のフォルダのコマ]");
    int Ix(string k) => fr.ByKey[k].Index;
    int smile = Ix("mouth/open/*smile"), shut = Ix("mouth/closed/*shut"), grin = Ix("mouth/closed/*grin");
    int shutX = Ix("mouth/closed/*shut:flipx"), openEye = Ix("eyes/*open_eye"), closedEye = Ix("eyes_closed/*closed_eye");
    VisibilityState Fr(SettingSet set, double vol = -1, FlipMode flip = FlipMode.None, long frame = 0, LayerOverrides? ov = null,
                       MouthMode mouth = MouthMode.VolumePriority, Vowel vowel = Vowel.Silent) =>
        StateResolver.Resolve(new StateInput
        {
            Psd = fr, Rules = new RuleOptions(), Settings = set, Overrides = ov == null ? [] : [ov], VoiceVolume = vol,
            Flip = flip, ItemFrame = frame, Fps = 30, Mouth = mouth, Vowel = vowel,
        });
    (byte R, byte G, byte B) Px(VisibilityState st, int x)
    {
        var p = CpuCompositor.ToStraightRgba(new CpuCompositor(fr).Render(RenderPlanner.Build(fr, st)));
        int i = x * 4; // 1行目で見る（どの行も同じ）
        return (p[i], p[i + 1], p[i + 2]);
    }

    var lipX = new SettingSet { LipSensitivityPercent = 100, LipSyncs = [new LipSyncSetting { TargetKey = "mouth/open/*smile", Frames = ["mouth/open/*smile", "mouth/closed/*shut"] }] };
    var c = Fr(lipX, -1);
    Check(c.IsShown(shut) && !c.EffectiveVisible[shut] && !c.IsShown(smile), "声なし: 非表示のフォルダの閉じた口を、開いた口の位置に描く");
    Check(c.Substitutes != null && c.Substitutes.Count == 1 && c.Substitutes[smile] == shut, "入れ替えを記録する（対象 → コマ）");
    Check(!c.IsShown(grin) && !c.EffectiveVisible[Ix("mouth/closed")], "「閉じ」フォルダは非表示のまま（中のほかの口は出ない）");
    Check(Px(c, 4) == (0, 0, 255), "合成: 閉じた口（青）がそのままの濃さで出る（「閉じ」フォルダの不透明度はかからない）");
    var o = Fr(lipX, 0.2);
    Check(o.IsShown(smile) && !o.IsShown(shut) && o.Substitutes == null && Px(o, 4) == (255, 0, 0), "声あり: 開いた口（赤）。入れ替えなし");
    Check(o.Hash != c.Hash, "入れ替えで指紋が変わる");
    Check(Fr(lipX, 0.2, mouth: MouthMode.AlwaysClosed).IsShown(shut) && Fr(lipX, -1, mouth: MouthMode.AlwaysOpen).IsShown(smile), "常に閉じる・常に開く");

    var showClosed = new LayerOverrides(); showClosed.Visible["mouth/closed"] = true;
    var cv = Fr(lipX, -1, ov: showClosed);
    Check(!cv.EffectiveVisible[shut] && cv.IsShown(shut) && cv.EffectiveVisible[grin],
          "「閉じ」フォルダがオンでも、コマは自分の位置には描かない（フォルダの中の表示中の口はそのまま）");
    var hideOpen = new LayerOverrides(); hideOpen.Visible["mouth/open/*smile"] = false;
    var off = Fr(lipX, -1, ov: hideOpen);
    Check(off.Substitutes == null && !off.IsShown(shut) && !off.IsShown(smile), "対象がオフなら動かない（今までどおり）");

    var cf = Fr(lipX, -1, flip: FlipMode.X);
    Check(cf.Substitutes != null && cf.Substitutes[smile] == shutX && cf.IsShown(shutX) && !cf.IsShown(shut) && Px(cf, 4) == (255, 0, 255),
          "左右反転: 反転用の閉じた口（紫）に入れ替える");

    var vw = new SettingSet { VowelLipSyncs = [new VowelLipSyncSetting { TargetKey = "mouth/open/*smile", A = "mouth/open/*smile", Silent = "mouth/closed/*shut" }] };
    var va = Fr(vw, 0.2, mouth: MouthMode.VowelPriority, vowel: Vowel.A);
    var vs = Fr(vw, -1, mouth: MouthMode.VowelPriority, vowel: Vowel.Silent);
    Check(va.IsShown(smile) && !va.IsShown(shut) && vs.IsShown(shut) && !vs.IsShown(smile) && Px(vs, 4) == (0, 0, 255), "母音口パク: 無音の口を別のフォルダから持ってくる");

    var bl = new SettingSet { Blinks = [new BlinkSetting { TargetKey = "eyes/*open_eye", Frames = ["eyes/*open_eye", "eyes_closed/*closed_eye"], RandomInterval = false, IntervalMinSeconds = 1, FrameLength = 1 }] };
    long fClosed = Enumerable.Range(0, 300).First(f => StateResolver.BlinkFrameIndex(bl.Blinks[0], f, 30, 0) == 1);
    long fOpen = Enumerable.Range(0, 300).First(f => StateResolver.BlinkFrameIndex(bl.Blinks[0], f, 30, 0) == 0);
    var b1 = Fr(bl, frame: fClosed);
    var b0 = Fr(bl, frame: fOpen);
    Check(b1.IsShown(closedEye) && !b1.IsShown(openEye) && Px(b1, 12) == (0, 255, 255), "目パチ: 非表示のフォルダの閉じた目（水色）を、開いた目の位置に描く");
    Check(b0.IsShown(openEye) && !b0.IsShown(closedEye) && Px(b0, 12) == (255, 255, 255), "目パチ: 開いた目（白）");

    var both = new SettingSet { LipSensitivityPercent = 100, LipSyncs = lipX.LipSyncs, Blinks = bl.Blinks };
    var bb = Fr(both, -1, frame: fClosed);
    Check(bb.Substitutes != null && bb.Substitutes.Count == 2 && Px(bb, 4) == (0, 0, 255) && Px(bb, 12) == (0, 255, 255), "口パクと目パチを同時に入れ替える");
}

// ---- フォルダのマスク・通過フォルダの不透明度（v0.1.11。PSDToolKit と同じ合成。make_mask_psd.py で作る mask.psd） ----
var maskPath = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(rulesPath)) ?? ".", "mask.psd");
if (File.Exists(maskPath))
{
    using var mp = PsdFile.Open(maskPath);
    Console.WriteLine("[フォルダのマスク・通過フォルダの不透明度]");
    var ms = StateResolver.Resolve(new StateInput { Psd = mp, Rules = new RuleOptions(), Overrides = [], VoiceVolume = -1, Fps = 30 });
    var mplan = RenderPlanner.Build(mp, ms);
    Check(mplan.Warnings.Count == 0, $"未対応の注意が出ない（{string.Join("、", mplan.Warnings)}）");
    Check(mplan.Layers.Count(l => l.IsGroup) == 2 && mp.ByKey["A"].HasFolderMask && mp.ByKey["B"].HasFolderMask && !mp.ByKey["C"].HasFolderMask,
          "マスクのあるフォルダ2つの画像を GPU に置く");
    Check(mplan.ContentBounds(mp.Width, mp.Height) == (0, 0, 48, 8), "マスクは描く範囲に数えない");
    Check(mplan.Ops.Count(o => o is PassThroughMaskOp) == 1, "マスク付きの通過フォルダは下の絵ごと1つの手順にする");

    var px = CpuCompositor.ToStraightRgba(new CpuCompositor(mp).Render(mplan));
    bool Near(int x, double r, double g, double b)
    {
        int i = x * 4; // 1行目で見る（どの行も同じ）
        return Math.Abs(px[i] - r) <= 2 && Math.Abs(px[i + 1] - g) <= 2 && Math.Abs(px[i + 2] - b) <= 2 && px[i + 3] == 255;
    }
    double half = 128 / 255.0, gray = 128;
    Check(Near(1, 255, 0, 0), "通常フォルダのマスク: 255 の所は中身のまま");
    Check(Near(5, 255 * half + gray * (1 - half), gray * (1 - half), gray * (1 - half)), "通常フォルダのマスク: 128 の所は半分");
    Check(Near(10, gray, gray, gray), "通常フォルダのマスク（外は黒）: 範囲の外は消える");
    Check(Near(20, 0, 0, gray), "通過フォルダのマスク（外は白）: 範囲の外は中身（乗算）が効く");
    Check(Near(30, gray, gray, gray), "通過フォルダのマスク: 0 の所は下の絵のまま");
    double g1 = 255 * half + gray * (1 - half), rb1 = gray * (1 - half);
    Check(Near(35, rb1, g1, rb1), "通過フォルダの不透明度: 中の要素に掛ける（緑）");
    Check(Near(45, 255 * half + rb1 * (1 - half), 255 * half + g1 * (1 - half), 255 * half + rb1 * (1 - half)),
          "通過フォルダの不透明度: 重なった所は、それぞれ薄くして重ねる（PSDToolKit と同じ）");
}

// ---- 合成テスト：PSD内の統合画像（Photoshopの合成結果）と比べる ----
if (args.Length > 1 && Directory.Exists(args[1]))
{
    Console.WriteLine("[合成（Photoshopの統合画像との比較）]");
    Console.WriteLine("  一致率 = 色の差が4以下の画素の割合（白背景に重ねて比較）");
    int pass = 0, total = 0;
    foreach (var f in Directory.EnumerateFiles(args[1], "*.psd", SearchOption.AllDirectories).OrderBy(x => x))
    {
        PsdFile? psd = null;
        try
        {
            psd = PsdFile.Open(f);
            if (!psd.CanDecodeColor || psd.All.Count == 0 || psd.Depth != 8) continue;
            var state = StateResolver.Resolve(new StateInput { Psd = psd, Rules = new RuleOptions { Asterisk = false, Exclamation = false } });
            var plan = RenderPlanner.Build(psd, state);
            var ours = new CpuCompositor(psd).Render(plan);
            var merged = psd.DecodeMergedRgba();
            int n = psd.Width * psd.Height, good = 0;
            double sum = 0;
            for (int i = 0; i < n; i++)
            {
                float a = ours[i * 4 + 3];
                int worst = 0;
                for (int k = 0; k < 3; k++)
                {
                    float c = ours[i * 4 + k] + (1 - a); // 白背景
                    int d = Math.Abs((int)MathF.Round(c * 255) - merged[i * 4 + k]);
                    worst = Math.Max(worst, d);
                    sum += d;
                }
                if (worst <= 4) good++;
            }
            double rate = good * 100.0 / n;
            total++;
            bool ok = rate >= 99.0;
            if (ok) pass++;
            var name = Path.GetRelativePath(args[1], f);
            var notes = plan.Warnings.Count > 0 ? "  ※" + string.Join(" / ", plan.Warnings) : "";
            Console.WriteLine($"  {(ok ? "OK  " : "差異")} {rate,6:F2}%  平均差 {sum / n / 3,5:F2}  {name}{notes}");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"  SKIP {Path.GetFileName(f)}: {ex.Message}");
        }
        finally { psd?.Dispose(); }
    }
    Console.WriteLine($"  → {pass}/{total} 件が一致率99%以上");
}

// ---- 速度の確認 ----
if (args.Length > 2 && File.Exists(args[2]))
{
    Console.WriteLine("[速度]");
    var sw = Stopwatch.StartNew();
    using var psd = PsdFile.Open(args[2]);
    var tOpen = sw.Elapsed;
    sw.Restart();
    VisibilityState? st = null;
    for (int i = 0; i < 100; i++)
        st = StateResolver.Resolve(new StateInput { Psd = psd, ItemFrame = i, Fps = 60, VoiceVolume = 0.1 });
    var tResolve = sw.Elapsed / 100;
    sw.Restart();
    RenderPlan? plan = null;
    for (int i = 0; i < 100; i++) plan = RenderPlanner.Build(psd, st!);
    var tPlan = sw.Elapsed / 100;
    sw.Restart();
    Parallel.ForEach(plan!.Layers, l => PsdFile.ReturnBuffer(psd.DecodeBgra(l)));
    var tDecode = sw.Elapsed;
    Console.WriteLine($"  構造の読み込み {tOpen.TotalMilliseconds:F1} ms / 要素 {psd.All.Count}");
    Console.WriteLine($"  表示状態の計算 {tResolve.TotalMilliseconds:F3} ms（1フレームあたり）");
    Console.WriteLine($"  合成手順の作成 {tPlan.TotalMilliseconds:F3} ms（1フレームあたり）");
    Console.WriteLine($"  表示中 {plan.Layers.Count} 枚の展開 {tDecode.TotalMilliseconds:F1} ms");
}

Console.WriteLine(failures == 0 ? "\nすべて成功" : $"\n失敗 {failures} 件");
return failures == 0 ? 0 : 1;
