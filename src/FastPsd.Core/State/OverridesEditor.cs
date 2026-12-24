using FastPsd.Core.Psd;
using FastPsd.Core.Settings;

namespace FastPsd.Core.State;

/// <summary>
/// レイヤーツリーでのクリックを、アイテムの差分（LayerOverrides）への変更に変換する。
/// 差分には「その操作」だけを記録し、PSDの状態や他のアイテムの差分には手を付けない。
/// </summary>
public static class OverridesEditor
{
    /// <summary>レイヤーのチェックを切り替えたときの新しい差分を返す（元の差分は変更しない）</summary>
    public static LayerOverrides SetVisible(LayerOverrides current, PsdFile psd, PsdLayer layer, bool visible, RuleOptions rules, ICollection<string> sliderGroups)
    {
        var o = current.Clone();
        string parentKey = layer.Parent?.Key ?? "";
        bool exclusive = sliderGroups.Contains(parentKey) || (rules.Asterisk && layer.Name.StartsWith('*'));
        if (exclusive && visible)
        {
            // 排他のグループでは「どれを選んだか」として1つの値で持つ（後から重ねた選択で丸ごと置き換わる）
            o.Select[parentKey] = layer.Key;
            o.Visible.Remove(layer.Key);
            foreach (var s in layer.Parent?.Children ?? psd.Roots)
                if (s != layer) o.Visible.Remove(s.Key);
        }
        else
        {
            o.Visible[layer.Key] = visible;
            if (!visible && o.Select.TryGetValue(parentKey, out var sel) && sel == layer.Key) o.Select.Remove(parentKey);
        }
        return o;
    }

    /// <summary>
    /// 中クリック（v0.1.8）：その要素をオンにし、同じフォルダのほかの要素（レイヤーもフォルダも）をオフにした新しい差分を返す。
    /// 「!」ルールがオンなら「!」の要素は常に表示なので触らない。反転用の要素（flipCounterparts）も触らない。親フォルダは変えない。
    /// すでにそれ1つだけがオンなら null（何もしない）。state はこのアイテムの今の表示状態（反転用への入れ替えの前）。
    /// </summary>
    public static LayerOverrides? Solo(LayerOverrides current, PsdFile psd, PsdLayer layer, RuleOptions rules, ICollection<string> sliderGroups,
        IReadOnlySet<int> flipCounterparts, bool[] visible)
    {
        var siblings = layer.Parent?.Children ?? psd.Roots;
        bool Untouched(PsdLayer s) => flipCounterparts.Contains(s.Index) || (rules.Exclamation && s.Name.StartsWith('!'));
        var others = siblings.Where(s => s != layer && !Untouched(s)).ToList();
        if (visible[layer.Index] && others.All(s => !visible[s.Index])) return null;

        // その要素をオンにする（「*」・スライダーのグループでは選択として記録し、同じグループのほかの要素はそれで消える）
        var o = SetVisible(current, psd, layer, true, rules, sliderGroups);
        string parentKey = layer.Parent?.Key ?? "";
        bool slider = sliderGroups.Contains(parentKey);
        bool asteriskSelect = !slider && rules.Asterisk && layer.Name.StartsWith('*');
        foreach (var s in others)
        {
            if (slider) break; // スライダーは選択だけで1つになる
            if (asteriskSelect && s.Name.StartsWith('*')) continue; // 「*」どうしは選択で消える
            o.Visible[s.Key] = false;
        }
        if (o.Select.TryGetValue(parentKey, out var sel) && sel != layer.Key) o.Select.Remove(parentKey);
        return o;
    }

    /// <summary>
    /// layer と同じフォルダの表示中の要素を、まとめて1つ上（up）または下にずらした新しい差分を返す。
    /// 表示中の要素がない、またはすでに端にあってずらせないときは null（循環しない。YMM4 標準の PSD 立ち絵と同じ）。
    /// 「!」ルールの要素と反転用の要素は飛ばす。「*」ルールの要素は「*」どうし、それ以外の要素はそれ以外どうしでずらす。
    /// </summary>
    public static LayerOverrides? Shift(LayerOverrides current, PsdFile psd, PsdLayer layer, bool up, RuleOptions rules, ICollection<string> sliderGroups,
        IReadOnlySet<int> flipCounterparts, bool[] visible)
    {
        string parentKey = layer.Parent?.Key ?? "";
        bool slider = sliderGroups.Contains(parentKey);
        bool IsAsterisk(PsdLayer s) => !slider && rules.Asterisk && s.Name.StartsWith('*');
        bool asterisk = IsAsterisk(layer);
        var siblings = layer.Parent?.Children ?? psd.Roots;
        var items = siblings.Where(s => !flipCounterparts.Contains(s.Index) && !(rules.Exclamation && s.Name.StartsWith('!')) && IsAsterisk(s) == asterisk).ToList();
        int step = up ? -1 : 1;

        if (slider || asterisk)
        {
            // 1つだけ表示するグループは、選択を隣に移す
            int now = items.FindIndex(s => visible[s.Index]);
            int next = now + step;
            if (now < 0 || next < 0 || next >= items.Count) return null;
            var selected = SetVisible(current, psd, items[next], true, rules, sliderGroups);
            // SetVisible は同じフォルダの差分をすべて消すので、「*」以外の要素の分は元に戻す
            if (asterisk)
                foreach (var s in siblings)
                    if (!IsAsterisk(s) && current.Visible.TryGetValue(s.Key, out var v)) selected.Visible[s.Key] = v;
            return selected;
        }

        if (!items.Any(s => visible[s.Index]) || visible[items[up ? 0 : ^1].Index]) return null;
        var o = current.Clone();
        // 残っている選択は表示の指定より優先されるので、ずらす要素のものは外して表示の指定に置き換える
        if (o.Select.TryGetValue(parentKey, out var sel) && items.Find(s => s.Key == sel) is { } old)
        {
            o.Select.Remove(parentKey);
            o.Visible[sel] = visible[old.Index];
        }
        for (int i = 0; i < items.Count; i++)
        {
            int from = i - step;
            bool v = from >= 0 && from < items.Count && visible[items[from].Index];
            if (v != visible[items[i].Index]) o.Visible[items[i].Key] = v;
        }
        return o;
    }

    /// <summary>スライダーで番号を選んだときの新しい差分（0 = グループ内の一番上の要素）</summary>
    public static LayerOverrides SelectIndex(LayerOverrides current, PsdFile psd, string groupKey, int index)
    {
        var children = groupKey.Length == 0 ? psd.Roots : psd.ByKey.TryGetValue(groupKey, out var g) ? g.Children : null;
        if (children == null || children.Count == 0) return current;
        index = Math.Clamp(index, 0, children.Count - 1);
        var o = current.Clone();
        o.Select[groupKey] = children[index].Key;
        foreach (var c in children) o.Visible.Remove(c.Key);
        return o;
    }

    /// <summary>そのグループで今表示されている要素の番号（なければ -1）</summary>
    public static int SelectedIndex(PsdFile psd, VisibilityState state, string groupKey)
    {
        var children = groupKey.Length == 0 ? psd.Roots : psd.ByKey.TryGetValue(groupKey, out var g) ? g.Children : null;
        if (children == null) return -1;
        for (int i = 0; i < children.Count; i++)
            if (state.Visible[children[i].Index]) return i;
        return -1;
    }

    /// <summary>この差分が直接触っているレイヤーのキー（ツリーで太字にする用）</summary>
    public static HashSet<string> TouchedKeys(LayerOverrides o)
    {
        var set = new HashSet<string>(o.Visible.Keys, StringComparer.Ordinal);
        foreach (var v in o.Select.Values) set.Add(v);
        return set;
    }
}
