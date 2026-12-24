using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using FastPsd.Core.Psd;
using FastPsd.Core.Settings;
using FastPsd.Core.State;
using YMM4FastPsd.Parameters;
using YMM4FastPsd.Rendering;
using YukkuriMovieMaker.Commons;

namespace YMM4FastPsd.UI;

/// <summary>
/// 立ち絵アイテム・表情アイテムの設定欄に出す画面。
/// 上段: プリセット、中段: 「レイヤー」「スライダー」の切り替え、下段: 状態表示。
/// ツリーのチェックはこのアイテムの差分として記録する（4章）。
/// </summary>
internal sealed class LayerTreeEditor : UserControl, IPropertyEditorControl
{
    IOverridesOwner? _owner;
    FastPsdCharacterParameter? _cp;
    PsdEntry? _entry;
    readonly LayerPreviewPopup _preview = new();
    ThumbnailSet? _thumbs;
    readonly Dictionary<int, LayerNodeViewModel> _nodes = new();
    readonly List<LayerNodeViewModel> _roots = new();
    bool _refreshQueued;
    bool _updatingPresetBox;

    readonly TreeView _tree;
    readonly StackPanel _sliderPanel;
    readonly ComboBox _presetBox;
    readonly TextBlock _status;
    readonly TabControl _tabs;

    public event EventHandler? BeginEdit;
    public event EventHandler? EndEdit;
    void IPropertyEditorControl.SetFocus() => _tree.Focus();

    public LayerTreeEditor()
    {
        Height = 460;
        var root = new DockPanel();

        // ---- プリセット ----
        // 幅で並べ方を切り替える（v1.2.0）：広いときは「プリセット」・プルダウン・ボタンを1行、
        // 狭いときはボタンを2行目に回す（以前は狭いとプルダウンが幅 0 になって消えていた）。
        // v1.4.5: 左に項目名の欄を作り、「プリセット」「レイヤー」をそこに置く。
        // 欄の幅は、文字からプルダウンまでのすき間が、上の「キャラクター」からプルダウンまでと同じになるように決める（UpdateLabelColumn。ユーザーの選択）。
        // 項目名の欄は何も操作しない場所なので、ここにカーソルがあればホイールで設定欄全体がスクロールする。
        var presetRow = new Grid { Margin = new Thickness(0, 0, 0, 4), Background = Brushes.Transparent };
        presetRow.ColumnDefinitions.Add(_presetLabelColumn);
        presetRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        presetRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        presetRow.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        presetRow.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var (presetLabelHost, presetLabel) = ItemLabel("プリセット", null);
        presetRow.Children.Add(presetLabelHost);
        UnderlineWhileHover(presetRow, presetLabel);
        var buttons = new WrapPanel(); // 2行目にも入りきらないボタンは、さらに下の行に折り返す
        buttons.Children.Add(SmallButton("保存", "現在の状態に名前を付けて、プリセットとして保存します", SavePreset));
        buttons.Children.Add(SmallButton("名前変更", "選んでいるプリセットの名前を変えます", RenamePreset));
        buttons.Children.Add(SmallButton("削除", "選んでいるプリセットを削除します", DeletePreset));
        buttons.Children.Add(SmallButton("リセット", "このアイテムで変更した内容をすべて取り消し、PSDの状態に戻します", ResetOverrides));
        Grid.SetColumn(buttons, 2);
        presetRow.Children.Add(buttons);
        _presetBox = new ComboBox
        {
            MinWidth = 60,
            ItemTemplate = PresetTemplate(),
            ToolTip = "選ぶと、その内容がこのアイテムにコピーされます（その後も自由に変更できます）。\n名前の左の星をクリックすると、お気に入りとして一覧の上に並びます。",
        };
        _presetBox.SelectionChanged += (_, _) => { if (!_updatingPresetBox) Safe("プリセットの適用", ApplyPreset); };
        // 一覧の中の星は、項目の選択より先に受け取る（選ばず・閉じずに、お気に入りだけ切り替える）
        _presetBox.PreviewMouseLeftButtonDown += OnPresetPreviewMouseDown;
        _presetBox.PreviewMouseLeftButtonUp += OnPresetPreviewMouseUp;
        Grid.SetColumn(_presetBox, 1);
        presetRow.Children.Add(_presetBox);
        void LayoutPresetRow()
        {
            var items = buttons.Children.OfType<Button>().ToList();
            bool wide = presetRow.ActualWidth >= _labelWidth + PresetBoxMinWidth + items.Sum(b => b.DesiredSize.Width);
            foreach (var b in items) b.Margin = new Thickness(4, wide ? 0 : 4, 0, 0);
            if (wide)
            {
                Grid.SetRow(buttons, 0); Grid.SetColumn(buttons, 2); Grid.SetColumnSpan(buttons, 1);
                buttons.HorizontalAlignment = HorizontalAlignment.Stretch;
            }
            else
            {
                Grid.SetRow(buttons, 1); Grid.SetColumn(buttons, 1); Grid.SetColumnSpan(buttons, 2);
                buttons.HorizontalAlignment = HorizontalAlignment.Right;
            }
        }
        presetRow.SizeChanged += (_, _) => LayoutPresetRow();
        DockPanel.SetDock(presetRow, Dock.Top);
        root.Children.Add(presetRow);

        // ---- 状態表示 ----
        _status = new TextBlock { TextWrapping = TextWrapping.Wrap, Opacity = 0.8, Margin = new Thickness(LabelColumnWidth, 4, 0, 0) };
        _layoutPresetRow = LayoutPresetRow;
        _presetLabelText = presetLabel;
        DockPanel.SetDock(_status, Dock.Bottom);
        root.Children.Add(_status);

        // ---- レイヤー / スライダー ----
        _tree = new TreeView { ItemTemplate = NodeTemplate() };
        VirtualizingPanel.SetIsVirtualizing(_tree, true);
        VirtualizingPanel.SetVirtualizationMode(_tree, VirtualizationMode.Recycling);
        ScrollViewer.SetCanContentScroll(_tree, true);
        _tree.ContextMenu = new ContextMenu();
        _tree.ContextMenuOpening += OnContextMenuOpening;

        _sliderPanel = new StackPanel { Margin = new Thickness(4) };
        _tabs = new TabControl();
        _tabs.Items.Add(new TabItem { Header = "レイヤー", Content = _tree });
        _tabs.Items.Add(new TabItem { Header = "スライダー", Content = new ScrollViewer { Content = _sliderPanel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto } });
        // v1.4.5: 説明はタブの見出しから、左の項目名「レイヤー」に移した（YMM4 の項目名と同じく、カーソルを合わせると出る）
        var layerRow = new Grid { Background = Brushes.Transparent };
        layerRow.ColumnDefinitions.Add(_layerLabelColumn);
        layerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var (layerLabelHost, layerLabel) = ItemLabel("レイヤー",
            "レイヤーの表示・プリセット・スライダー。中クリックでその要素だけを表示（同じフォルダのほかの要素をオフ）、Ctrl・Shift・右ボタンのどれかを押しながらホイールで同じフォルダの表示中の要素を上下にずらす、右クリックで口パク・母音口パク・目パチ・スライダー化を設定できます");
        layerRow.Children.Add(layerLabelHost);
        Grid.SetColumn(_tabs, 1);
        layerRow.Children.Add(_tabs);
        UnderlineWhileHover(layerRow, layerLabel);
        root.Children.Add(layerRow);

        // ---- サムネイルの拡大表示（カーソルを合わせるとすぐ右隣に出す） ----
        _tree.PreviewMouseMove += OnTreeMouseMove;
        _tree.MouseLeave += (_, _) => _preview.Hide();
        _tree.PreviewMouseWheel += (_, _) => _preview.Hide();
        _tree.PreviewMouseDown += (_, _) => _preview.Hide();
        _tree.PreviewMouseDown += OnTreeMiddleDown; // 中クリックで「それ1つだけ」（v0.1.8）
        _tree.PreviewMouseWheel += OnTreeShiftWheel;
        _tree.PreviewMouseRightButtonDown += (_, _) => _rightWheelUsed = false;
        _tabs.SelectionChanged += (_, e) => { if (ReferenceEquals(e.OriginalSource, _tabs)) _preview.Hide(); };

        // v1.4.5: 右に 5px 空ける（レイヤーの四角とプリセットのボタンの右端をそろえる）
        root.Margin = new Thickness(0, 0, RightGap, 0);
        Content = root;
        // 注意: Unloaded では接続を切らない。
        // YMM4 の編集欄は、表情・ボイスアイテムがあるときなどに一時的に画面から外して付け直すことがあり、
        // そのとき SetBindings は呼び直されない。ここで切ると、表示だけ残って操作が効かなくなる。
        // 接続を切るのは ClearBindings（Detach）のときだけにし、ここでは共有イベントの購読だけを外す。
        // 上の項目名は、画面に並んでから位置が決まるので、並び終わってから測る（大きさが変わったときも測り直す）
        SizeChanged += (_, _) => Dispatcher.BeginInvoke(UpdateLabelColumn, System.Windows.Threading.DispatcherPriority.Loaded);
        Loaded += (_, _) => { ApplyPresetItemStyle(); Dispatcher.BeginInvoke(UpdateLabelColumn, System.Windows.Threading.DispatcherPriority.Loaded);  FastPsdLog.Info($"エディタ Loaded {FastPsdLog.Id(this)} owner={FastPsdLog.Id(_owner)}"); SubscribeShared(); QueueRefresh(); };
        Unloaded += (_, _) => { FastPsdLog.Info($"エディタ Unloaded {FastPsdLog.Id(this)} owner={FastPsdLog.Id(_owner)}"); _preview.Hide(); UnsubscribeShared(); };
    }

    Button SmallButton(string text, string tip, Action action)
    {
        var b = new Button { Content = text, ToolTip = tip, Margin = new Thickness(4, 0, 0, 0), Padding = new Thickness(6, 1, 6, 1) };
        b.Click += (_, _) => Safe(text, action);
        return b;
    }

    /// <summary>操作中のエラーを握りつぶさず、内容を表示する</summary>
    void Safe(string what, Action action)
    {
        try { action(); }
        catch (Exception ex)
        {
            FastPsdLog.Error($"「{what}」でエラー owner={FastPsdLog.Id(_owner)}", ex);
            MessageBox.Show(Window.GetWindow(this), $"「{what}」でエラーが発生しました。\n{ex.GetType().Name}: {ex.Message}", "高速PSD立ち絵");
        }
    }

    // ------------------------------------------------------------------
    // 接続・切断
    // ------------------------------------------------------------------

    bool _sharedSubscribed;

    public void Attach(IOverridesOwner owner, FastPsdCharacterParameter? cp)
    {
        Detach();
        FastPsdLog.Info($"エディタ接続 {FastPsdLog.Id(this)} owner={FastPsdLog.Id(owner)} character={FastPsdLog.Id(cp)} psd={cp?.FilePath}");
        _owner = owner;
        _cp = cp;
        if (owner is INotifyPropertyChanged o) o.PropertyChanged += OnOwnerChanged;
        if (cp != null) cp.PropertyChanged += OnCharacterChanged;
        SubscribeShared();
        LoadPsd();
    }

    /// <summary>エディタを編集対象から切り離す（YMM4 の ClearBindings から呼ばれる）</summary>
    public void Detach()
    {
        _preview.Hide();
        if (_owner != null) FastPsdLog.Info($"エディタ切断 {FastPsdLog.Id(this)} owner={FastPsdLog.Id(_owner)}");
        if (_owner is INotifyPropertyChanged o) o.PropertyChanged -= OnOwnerChanged;
        if (_cp != null) _cp.PropertyChanged -= OnCharacterChanged;
        UnsubscribeShared();
        _thumbs = null;
        if (_entry != null) PsdRegistry.Release(_entry);
        _entry = null;
        _owner = null;
        _cp = null;
        // 切り離した後に古いツリーが操作できる状態で残らないようにする
        _nodes.Clear();
        _roots.Clear();
        _tree.ItemsSource = null;
        _sliderPanel.Children.Clear();
        _sliderSignature = "\u0000";
        _status.Text = "";
    }

    void SubscribeShared()
    {
        if (_sharedSubscribed || _owner == null) return;
        SettingsStore.Changed += OnSettingsChanged;
        if (_thumbs != null) _thumbs.Updated += OnThumbsUpdated;
        _sharedSubscribed = true;
    }

    void UnsubscribeShared()
    {
        if (!_sharedSubscribed) return;
        SettingsStore.Changed -= OnSettingsChanged;
        if (_thumbs != null) _thumbs.Updated -= OnThumbsUpdated;
        _sharedSubscribed = false;
    }

    // どちらも描画スレッドなどから来ることがあるので、画面のスレッドに移してから処理する
    void OnOwnerChanged(object? sender, PropertyChangedEventArgs e) => Dispatcher.BeginInvoke(QueueRefresh);
    void OnSettingsChanged(string path) => Dispatcher.BeginInvoke(QueueRefresh);
    void OnThumbsUpdated() => Dispatcher.BeginInvoke(ApplyThumbnails);

    void OnCharacterChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(FastPsdCharacterParameter.FilePath)) Dispatcher.BeginInvoke(LoadPsd);
        else Dispatcher.BeginInvoke(QueueRefresh);
    }

    void QueueRefresh()
    {
        if (_refreshQueued) return;
        _refreshQueued = true;
        Dispatcher.BeginInvoke(() => { _refreshQueued = false; Refresh(); });
    }

    void LoadPsd()
    {
        _preview.Hide();
        if (_thumbs != null && _sharedSubscribed) _thumbs.Updated -= OnThumbsUpdated;
        _thumbs = null;
        if (_entry != null) PsdRegistry.Release(_entry);
        _entry = null;
        _nodes.Clear();
        _roots.Clear();
        _tree.ItemsSource = null;

        var path = _cp?.FilePath;
        if (string.IsNullOrEmpty(path))
        {
            _status.Text = _cp == null ? "キャラクターの立ち絵の種類が「高速PSD立ち絵」ではありません。" : "キャラクター設定でPSDファイルを選んでください。";
            return;
        }
        try
        {
            _entry = PsdRegistry.Acquire(path);
        }
        catch (Exception ex)
        {
            _status.Text = $"PSDを開けませんでした: {ex.Message}";
            FastPsdLog.Error($"PSDを開けませんでした: {path}", ex);
            return;
        }

        foreach (var l in _entry.Psd.Roots) _roots.Add(BuildNode(l));
        _tree.ItemsSource = _roots;
        _thumbs = ThumbnailService.Get(_entry);
        if (_sharedSubscribed) _thumbs.Updated += OnThumbsUpdated;
        ApplyThumbnails();
        Refresh();
    }

    LayerNodeViewModel BuildNode(PsdLayer l)
    {
        var vm = new LayerNodeViewModel(l, OnToggle);
        _nodes[l.Index] = vm;
        foreach (var c in l.Children) vm.Children.Add(BuildNode(c));
        return vm;
    }

    /// <summary>カーソルの下がレイヤーのサムネイルなら拡大表示を出し、それ以外なら消す</summary>
    void OnTreeMouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (e.OriginalSource is Image img && img.DataContext is LayerNodeViewModel vm && !vm.IsGroup && _entry != null)
            _preview.Show(img, _entry.Psd, vm.Layer, vm.Thumbnail);
        else
            _preview.Hide();
    }

    void ApplyThumbnails()
    {
        if (_thumbs == null) return;
        lock (_thumbs.Images)
            foreach (var (index, img) in _thumbs.Images)
                if (_nodes.TryGetValue(index, out var vm) && vm.Thumbnail == null) vm.Thumbnail = img;
        ApplySliderThumbnails();
        UpdateStatus();
    }

    // ------------------------------------------------------------------
    // 表示の更新
    // ------------------------------------------------------------------

    /// <summary>このアイテムのルール（v0.1.6 からアイテムごと）</summary>
    RuleOptions Rules => (_owner as ILayerOptionsOwner).GetRules();

    /// <summary>相手のいる反転用の要素（「:flip」ルールがオンのときだけ）。薄く表示して操作できないようにする</summary>
    IReadOnlySet<int> FlipCounterparts => _entry != null && Rules.Flip ? FlipMap.For(_entry.Psd).Flipped : EmptyIndexSet;
    static readonly IReadOnlySet<int> EmptyIndexSet = new HashSet<int>();

    SettingSet? CurrentSet => _cp == null ? null : EditorContext.GetSet(_cp);

    void Refresh()
    {
        if (_entry == null || _owner == null) return;
        var psd = _entry.Psd;
        var set = CurrentSet;
        var overrides = _owner.GetOverrides();

        // ツリーには口パク・目パチを反映しない（コマが勝手に切り替わって見えないように）
        var viewSet = set == null ? null : new SettingSet { SliderGroups = set.SliderGroups };
        var rules = Rules;
        var flip = (_owner as ILayerOptionsOwner)?.Flip.ToMode() ?? FlipMode.None;
        var state = StateResolver.Resolve(new StateInput { Psd = psd, Rules = rules, Settings = viewSet, Overrides = [overrides], Flip = flip });
        // 通常用のチェックは入れ替えの前の状態（操作するのは通常用）、反転用は入れ替えたあとの状態を見せる
        var flipped = FlipCounterparts;
        var shownCheck = state.BeforeFlip ?? state.Visible;
        var touched = OverridesEditor.TouchedKeys(overrides);
        var lipTargets = set?.LipSyncs.Select(s => s.TargetKey).ToHashSet() ?? [];
        var blinkTargets = set?.Blinks.Select(s => s.TargetKey).ToHashSet() ?? [];
        // 連動差分（v1.4.1）。印は [連動]（ユーザーの選択）
        var linked = set?.Blinks.SelectMany(b => b.FrameLinks.Values.SelectMany(v => v)).ToHashSet() ?? [];
        var vowelTargets = set?.VowelLipSyncs.Select(s => s.TargetKey).ToHashSet() ?? [];
        var sliders = set?.SliderGroups.ToHashSet() ?? [];
        bool excl = rules.Exclamation;

        foreach (var l in psd.All)
        {
            if (!_nodes.TryGetValue(l.Index, out var vm)) continue;
            bool isFlip = flipped.Contains(l.Index) || HasFlipAncestor(l, flipped);
            vm.SetCheckedSilently(isFlip ? state.Visible[l.Index] : shownCheck[l.Index]);
            vm.IsCheckEnabled = !isFlip && !(excl && l.Name.StartsWith('!'));
            vm.RowOpacity = isFlip ? 0.35 : l.Parent == null || state.EffectiveVisible[l.Parent.Index] || (state.BeforeFlip != null && IsEffective(state.BeforeFlip, l.Parent)) ? 1.0 : 0.45;
            vm.NameWeight = touched.Contains(l.Key) ? FontWeights.Bold : FontWeights.Normal;
            var badges = new List<string>();
            if (sliders.Contains(l.Key)) badges.Add("[スライダー]");
            if (lipTargets.Contains(l.Key)) badges.Add("[口パク]");
            if (vowelTargets.Contains(l.Key)) badges.Add("[母音口パク]");
            if (blinkTargets.Contains(l.Key)) badges.Add("[目パチ]");
            if (linked.Contains(l.Key)) badges.Add("[連動]");
            vm.Badge = string.Join(" ", badges);
        }

        RefreshPresets(set, overrides);
        RefreshSliders(psd, set, state);
        _planWarnings = FastPsd.Core.Compose.RenderPlanner.Build(psd, state, (_owner as ILayerOptionsOwner)?.ApplyFolderClipping ?? false).Warnings;
        UpdateStatus();
    }

    IReadOnlyList<string> _planWarnings = [];

    static bool HasFlipAncestor(PsdLayer l, IReadOnlySet<int> flipped)
    {
        for (var p = l.Parent; p != null; p = p.Parent)
            if (flipped.Contains(p.Index)) return true;
        return false;
    }

    static bool IsEffective(bool[] vis, PsdLayer l)
    {
        for (var x = l; x != null; x = x.Parent)
            if (!vis[x.Index]) return false;
        return true;
    }

    void UpdateStatus()
    {
        if (_entry == null) return;
        var parts = new List<string>();
        if (_thumbs != null && !string.IsNullOrEmpty(_thumbs.Status)) parts.Add(_thumbs.Status);
        if (_cp != null && CurrentSet == null) parts.Add("設定セット: なし（口パク・目パチ・スライダー・プリセットを設定すると自動で作られます）");
        else if (CurrentSet is { } s) parts.Add($"設定セット: {s.Name}");
        var warnings = _planWarnings.Concat(_entry.Psd.Warnings).Distinct().ToList();
        if (warnings.Count > 0) parts.Add("注意: " + string.Join(" / ", warnings.Take(4)) + (warnings.Count > 4 ? $" ほか{warnings.Count - 4}件" : ""));
        _status.Text = string.Join("\n", parts);
    }

    // ------------------------------------------------------------------
    // 差分の変更
    // ------------------------------------------------------------------

    void OnToggle(LayerNodeViewModel vm, bool value)
    {
        if (_entry == null || _owner == null)
        {
            FastPsdLog.Info($"チェックの変更を無視（編集対象なし） {vm.Layer.Key}");
            return;
        }
        if (FlipCounterparts.Contains(vm.Layer.Index) || HasFlipAncestor(vm.Layer, FlipCounterparts)) { QueueRefresh(); return; } // 反転用は操作できない
        var sliders = CurrentSet?.SliderGroups ?? [];
        var next = OverridesEditor.SetVisible(_owner.GetOverrides(), _entry.Psd, vm.Layer, value, Rules, sliders);
        Commit(next);
    }

    /// <summary>中クリック：その要素をオンにし、同じフォルダのほかの要素をすべてオフにする（「*」に似た動き）</summary>
    void OnTreeMiddleDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (e.ChangedButton != System.Windows.Input.MouseButton.Middle) return;
        var vm = FindNode(e.OriginalSource as DependencyObject);
        if (vm == null || _entry == null || _owner == null) return;
        e.Handled = true;
        Safe("それ1つだけにする", () =>
        {
            var flipped = FlipCounterparts;
            if (flipped.Contains(vm.Layer.Index) || HasFlipAncestor(vm.Layer, flipped)) return; // 反転用は操作できない
            var set = CurrentSet;
            var overrides = _owner.GetOverrides();
            var rules = Rules;
            var viewSet = set == null ? null : new SettingSet { SliderGroups = set.SliderGroups };
            var state = StateResolver.Resolve(new StateInput { Psd = _entry.Psd, Rules = rules, Settings = viewSet, Overrides = [overrides] });
            var next = OverridesEditor.Solo(overrides, _entry.Psd, vm.Layer, rules, set?.SliderGroups ?? [], flipped, state.Visible);
            if (next == null) return; // すでにそれ1つだけ
            FastPsdLog.Info($"中クリックで「{vm.Layer.Key}」だけにする");
            Commit(next);
        });
    }

    /// <summary>右ボタン＋ホイールを使ったか（ボタンを離したときに右クリックメニューを出さない）</summary>
    bool _rightWheelUsed;

    /// <summary>Ctrl・Shift・右ボタンのどれか＋ホイール：同じフォルダの表示中の要素を、まとめて1つ上・下にずらす（YMM4 標準の PSD 立ち絵と同じ操作）</summary>
    void OnTreeShiftWheel(object sender, System.Windows.Input.MouseWheelEventArgs e)
    {
        bool right = e.RightButton == System.Windows.Input.MouseButtonState.Pressed;
        var shiftKeys = System.Windows.Input.ModifierKeys.Control | System.Windows.Input.ModifierKeys.Shift;
        if (e.Delta == 0 || (!right && (System.Windows.Input.Keyboard.Modifiers & shiftKeys) == 0)) return;
        var vm = FindNode(e.OriginalSource as DependencyObject);
        if (vm == null || _entry == null || _owner == null) return;
        e.Handled = true;
        if (right) _rightWheelUsed = true;
        Safe("表示中の要素をずらす", () =>
        {
            var flipped = FlipCounterparts;
            if (flipped.Contains(vm.Layer.Index) || HasFlipAncestor(vm.Layer, flipped)) return; // 反転用は操作できない
            var set = CurrentSet;
            var overrides = _owner.GetOverrides();
            var rules = Rules;
            var viewSet = set == null ? null : new SettingSet { SliderGroups = set.SliderGroups };
            var state = StateResolver.Resolve(new StateInput { Psd = _entry.Psd, Rules = rules, Settings = viewSet, Overrides = [overrides] });
            var next = OverridesEditor.Shift(overrides, _entry.Psd, vm.Layer, e.Delta > 0, rules, set?.SliderGroups ?? [], flipped, state.Visible);
            if (next != null) Commit(next);
        });
    }

    void Commit(LayerOverrides next, Action? alsoChange = null)
    {
        if (_owner == null)
        {
            FastPsdLog.Info($"変更を無視（編集対象なし） {FastPsdLog.Id(this)}");
            return;
        }
        var json = next.IsEmpty ? "" : next.ToJson();
        FastPsdLog.Info($"差分を変更 owner={FastPsdLog.Id(_owner)} visible={next.Visible.Count} select={next.Select.Count} {json}");
        BeginEdit?.Invoke(this, EventArgs.Empty);
        alsoChange?.Invoke(); // 同じ「元に戻す」の単位にまとめる
        _owner.OverridesJson = json;
        EndEdit?.Invoke(this, EventArgs.Empty);
        Refresh();
    }

    void ResetOverrides()
    {
        if (_owner == null || _owner.GetOverrides().IsEmpty) return;
        if (MessageBox.Show(Window.GetWindow(this), "このアイテムで変更した内容をすべて取り消しますか？", "高速PSD立ち絵", MessageBoxButton.OKCancel) != MessageBoxResult.OK) return;
        Commit(new LayerOverrides());
    }

    // ------------------------------------------------------------------
    // プリセット（設定セットごと）
    // ------------------------------------------------------------------

    void RefreshPresets(SettingSet? set, LayerOverrides current)
    {
        _updatingPresetBox = true;
        try
        {
            // お気に入りが上（お気に入り同士・それ以外同士は保存した順）
            var entries = set?.PresetsInDisplayOrder().Select(p => new PresetListItem { Name = p.Name, Favorite = p.Favorite }).ToList() ?? [];
            var shown = _presetBox.Items.OfType<PresetListItem>().ToList();
            if (!shown.Select(e => (e.Name, e.Favorite)).SequenceEqual(entries.Select(e => (e.Name, e.Favorite))))
            {
                bool wasOpen = _presetBox.IsDropDownOpen;
                _presetBox.Items.Clear();
                foreach (var e in entries) _presetBox.Items.Add(e);
                if (wasOpen && !_presetBox.IsDropDownOpen) _presetBox.IsDropDownOpen = true; // 星を切り替えても一覧は開いたまま
            }
            // 今の差分と同じプリセットがあれば、それを選択表示にする
            var json = current.ToJson();
            var match = set?.Presets.FirstOrDefault(p => p.Overrides.ToJson() == json);
            _presetBox.SelectedItem = _presetBox.Items.OfType<PresetListItem>().FirstOrDefault(i => i.Name == match?.Name);
        }
        finally { _updatingPresetBox = false; }
    }

    void ApplyPreset()
    {
        if (SelectedPresetName is not { } name) return;
        var preset = CurrentSet?.Presets.FirstOrDefault(p => p.Name == name);
        if (preset == null) return;
        // 標準から取り込んだプリセットには、選んだときにアイテムのルールを変える指定があることがある（「!」の要素を隠すものなど）
        Commit(preset.Overrides.Clone(), () =>
        {
            if (_owner is not ILayerOptionsOwner o) return;
            if (preset.AsteriskRule is bool a && o.AsteriskRule != a) { o.AsteriskRule = a; FastPsdLog.Info($"プリセット「{preset.Name}」で「*」ルールを{(a ? "オン" : "オフ")}"); }
            if (preset.ExclamationRule is bool e && o.ExclamationRule != e) { o.ExclamationRule = e; FastPsdLog.Info($"プリセット「{preset.Name}」で「!」ルールを{(e ? "オン" : "オフ")}"); }
        });
    }

    string? SelectedPresetName => (_presetBox.SelectedItem as PresetListItem)?.Name;

    // ---- お気に入り（v0.1.4） ----

    /// <summary>星を押したときのプリセット（離したときに同じ星なら切り替える）</summary>
    PresetListItem? _starPressed;

    void OnPresetPreviewMouseDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        _starPressed = null;
        if (FavoriteStarInList(e.OriginalSource) is not { DataContext: PresetListItem item }) return;
        _starPressed = item;
        e.Handled = true; // 項目の選択・一覧を閉じる動作をさせない
    }

    void OnPresetPreviewMouseUp(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        var pressed = _starPressed;
        _starPressed = null;
        if (FavoriteStarInList(e.OriginalSource) is not { DataContext: PresetListItem item }) return;
        e.Handled = true;
        if (pressed == null || pressed.Name != item.Name || _cp == null) return;
        Safe("お気に入りの切り替え", () =>
        {
            bool? now = null;
            EditorContext.UpdateSet(_cp, s => now = s.ToggleFavorite(item.Name));
            FastPsdLog.Info($"プリセットのお気に入り「{item.Name}」→ {now}");
            QueueRefresh(); // 一覧の並べ替えは、このクリックの処理が終わってから行う
        });
    }

    /// <summary>
    /// クリックされた要素が、一覧（ドロップダウン）の中の星なら、その星を返す。
    /// 閉じた欄の星は表示だけなので null（ふつうに一覧を開く）。
    /// </summary>
    static FrameworkElement? FavoriteStarInList(object source)
    {
        FrameworkElement? star = null;
        var d = source as DependencyObject;
        while (d != null)
        {
            if (d is FrameworkElement fe && fe.Tag as string == FavoriteStarTag) star = fe;
            if (d is ComboBoxItem) return star;
            if (d is ComboBox) return null;
            d = d is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d);
        }
        return null;
    }

    const string FavoriteStarTag = "FavoriteStar";
    bool _presetItemStyleApplied;

    /// <summary>
    /// 一覧の項目の左の余白を、動く立ち絵の星の位置にそろえる（星の枠はその位置から始まる）。
    /// 見た目は YMM4 のテーマの項目スタイルを引き継ぎ、左の余白だけ変える。テーマは画面に載ってから読めるので Loaded で行う。
    /// </summary>
    void ApplyPresetItemStyle()
    {
        if (_presetItemStyleApplied) return;
        _presetItemStyleApplied = true;
        var baseStyle = TryFindResource(typeof(ComboBoxItem)) as Style;
        var pad = new Thickness(4, 1, 4, 1);
        for (var st = baseStyle; st != null; st = st.BasedOn)
        {
            var setter = st.Setters.OfType<Setter>().FirstOrDefault(x => x.Property == PaddingProperty);
            if (setter?.Value is Thickness t) { pad = t; break; }
        }
        var style = new Style(typeof(ComboBoxItem), baseStyle);
        // 項目の高さは上下に 3 ずつ足して 6 高くする（v1.1.0。ユーザーの依頼。星と名前は上下の中央のまま）
        style.Setters.Add(new Setter(PaddingProperty, new Thickness(PresetStarLeft, pad.Top + PresetItemExtraHeight / 2, pad.Right, pad.Bottom + PresetItemExtraHeight / 2)));
        _presetBox.ItemContainerStyle = style;
        _choiceItemStyle = style;
        foreach (var row in _sliderPanel.Children.OfType<SliderRow>()) row.SetItemStyle(style);
    }

    /// <summary>プリセットと同じ項目スタイル（スライダーのプルダウンにも使う。v1.2.0）</summary>
    Style? _choiceItemStyle;

    /// <summary>項目の左端から星の枠まで（動く立ち絵の画面〔拡大率125%〕で、項目の左端から星の見える端まで 6px）</summary>
    const double PresetStarLeft = 4.5;

    /// <summary>YMM4 の設定欄の項目名の欄の幅（EditorRealization.Mount の 80px。v1.4.5）</summary>
    const double LabelColumnWidth = 80;

    /// <summary>上にある YMM4 の項目名（立ち絵アイテムの一番上の項目）。この文字からプルダウンまでのすき間にそろえる</summary>
    const string ReferenceLabel = "キャラクター";

    readonly ColumnDefinition _presetLabelColumn = new() { Width = new GridLength(LabelColumnWidth) };
    readonly ColumnDefinition _layerLabelColumn = new() { Width = new GridLength(LabelColumnWidth) };
    double _labelWidth = LabelColumnWidth;
    Action? _layoutPresetRow;
    TextBlock? _presetLabelText;

    /// <summary>
    /// 項目名の欄の幅を決める（v1.4.5。ユーザーの選択 1A）。
    /// 上にある YMM4 の項目名「キャラクター」の文字の右端から入力欄（行の左端から 80px）までのすき間を、画面の上で実際に測り、
    /// 「プリセット」「レイヤー」の長いほうの文字の後ろに同じすき間を空ける。
    /// YMM4 の項目名は、設定によって左寄せ・中央・右寄せになり、入りきらなければ縮むので、計算ではなく実際の位置を使う
    /// （最初の版は左寄せを前提に計算していたため、中央寄せの画面ではすき間が広すぎた。2026-12-20）。
    /// 見つからないときは左寄せとして計算する。
    /// </summary>
    void UpdateLabelColumn()
    {
        if (_presetLabelText is not { } tb || !IsLoaded) return;
        double Measure(string text)
        {
            var t = new TextBlock
            {
                Text = text, FontFamily = tb.FontFamily, FontSize = tb.FontSize, FontWeight = tb.FontWeight,
                FontStyle = tb.FontStyle, FontStretch = tb.FontStretch,
            };
            t.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            return t.DesiredSize.Width;
        }
        double room = LabelColumnWidth - 12; // YMM4 の項目名は、入りきらなければ縮める（Viewbox）
        double own = Math.Min(Math.Max(Measure("プリセット"), Measure("レイヤー")), room);
        double gap;
        string how;
        if (FindReferenceLabel() is { } refLabel && refLabel.ActualWidth > 0)
        {
            // 文字の右端を、この画面の座標で求める（Viewbox で縮んでいてもよい）。この画面の左端は YMM4 の行の左端と同じ
            double right = refLabel.TranslatePoint(new Point(refLabel.ActualWidth, 0), this).X;
            gap = LabelColumnWidth - right;
            how = $"画面の「{ReferenceLabel}」の右端 {right:F1}";
        }
        else
        {
            gap = LabelColumnWidth - 6 - Math.Min(Measure(ReferenceLabel), room);
            how = "左寄せとして計算";
        }
        gap = Math.Max(gap, 4);
        double width = Math.Round(Math.Clamp(6 + own + gap, own + 12, LabelColumnWidth));
        if (width == _labelWidth) return;
        _labelWidth = width;
        _presetLabelColumn.Width = new GridLength(width);
        _layerLabelColumn.Width = new GridLength(width);
        _status.Margin = new Thickness(width, 4, 0, 0);
        _layoutPresetRow?.Invoke();
        FastPsdLog.Info($"項目名の欄の幅 {width}（すき間 {gap:F1}。{how}。「プリセット」「レイヤー」{own:F1}）");
    }

    WeakReference<TextBlock>? _referenceLabel;

    /// <summary>
    /// 同じ設定欄にある YMM4 の項目名「キャラクター」を探す（立ち絵アイテム・表情アイテム・ボイスアイテムの一番上の項目）。
    /// この画面から親をたどり、近い親から順にその中を探す（この画面の中は探さない）。見つけたものは覚えておく。
    /// </summary>
    TextBlock? FindReferenceLabel()
    {
        if (_referenceLabel != null && _referenceLabel.TryGetTarget(out var cached) && cached.IsLoaded && cached.IsVisible) return cached;
        _referenceLabel = null;
        DependencyObject? child = this;
        int budget = 20000;
        for (int level = 0; level < 20 && child != null; level++)
        {
            var parent = VisualTreeHelper.GetParent(child);
            if (parent == null) break;
            if (Search(parent, child) is { } found)
            {
                _referenceLabel = new WeakReference<TextBlock>(found);
                return found;
            }
            child = parent;
        }
        return null;

        TextBlock? Search(DependencyObject node, DependencyObject skip)
        {
            if (--budget < 0) return null;
            if (node is TextBlock t && t.Text == ReferenceLabel && t.IsVisible) return t;
            int n = VisualTreeHelper.GetChildrenCount(node);
            for (int i = 0; i < n; i++)
            {
                var c = VisualTreeHelper.GetChild(node, i);
                if (ReferenceEquals(c, skip) || ReferenceEquals(c, this)) continue;
                if (Search(c, skip) is { } r) return r;
            }
            return null;
        }
    }

    /// <summary>右端の余白（v1.4.5）</summary>
    const double RightGap = 5;

    /// <summary>
    /// YMM4 の項目名と同じ形の文字を作る（v1.4.5）。
    /// YMM4 は高さ 26px・左右 6px の余白の Grid に、縮小だけする Viewbox で包んだ TextBlock を置き、説明をツールチップにする。
    /// 位置は YMM4 の設定（左・中央・右）に従わず、いつも左寄せ。
    /// </summary>
    static (FrameworkElement Host, TextBlock Text) ItemLabel(string text, string? description)
    {
        var tb = new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center };
        var host = new Grid
        {
            Height = 26, Margin = new Thickness(6, 0, 6, 0), VerticalAlignment = VerticalAlignment.Top,
            Background = Brushes.Transparent, ToolTip = description,
        };
        host.Children.Add(new Viewbox { Child = tb, StretchDirection = StretchDirection.DownOnly, HorizontalAlignment = HorizontalAlignment.Left });
        return (host, tb);
    }

    /// <summary>YMM4 と同じく、その項目の行にカーソルがある間だけ項目名に下線を引く（v1.4.5）</summary>
    static void UnderlineWhileHover(UIElement row, TextBlock label)
    {
        row.MouseEnter += (_, _) => label.TextDecorations = TextDecorations.Underline;
        row.MouseLeave += (_, _) => label.TextDecorations = null;
    }

    /// <summary>プリセット行を1行に並べるときに、プルダウンに残す最小の幅（v1.2.0）</summary>
    const double PresetBoxMinWidth = 150;

    /// <summary>一覧の項目を、テーマの高さより高くする量（v1.1.0）</summary>
    const double PresetItemExtraHeight = 6;

    /// <summary>
    /// プリセットの一覧の項目（閉じた欄にも同じものを使う）。
    /// 星は 15×15 の枠に横幅 13.6 の五角の星、星の枠から名前まで 6（動く立ち絵の画面〔拡大率125%〕で、星 17px・星から次の要素まで 8px）。
    /// 星の当たり判定は周り 4 ずつ広げる（見た目の位置は変えない）。
    /// オン: 黄色（#FFE061 → #D7A548）、オフ: 文字の色。閉じた欄では、お気に入りでなければ星を出さない（場所は空けておく）。
    /// </summary>
    static DataTemplate PresetTemplate() => (DataTemplate)System.Windows.Markup.XamlReader.Parse("""
        <DataTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
            <StackPanel Orientation="Horizontal">
                <Border x:Name="StarHit" Tag="FavoriteStar" Background="Transparent" Margin="-4,-4,2,-4" Padding="4" VerticalAlignment="Center">
                    <Path x:Name="Star" Width="15" Height="15" Stretch="None" SnapsToDevicePixels="False"
                          Data="STAR_GEOMETRY"
                          Fill="{DynamicResource {x:Static SystemColors.ControlTextBrushKey}}"/>
                </Border>
                <TextBlock Text="{Binding Name}" VerticalAlignment="Center"/>
            </StackPanel>
            <DataTemplate.Triggers>
                <DataTrigger Binding="{Binding Favorite}" Value="True">
                    <Setter TargetName="Star" Property="Fill">
                        <Setter.Value>
                            <LinearGradientBrush StartPoint="0,0" EndPoint="0,1">
                                <GradientStop Color="#FFE061" Offset="0"/>
                                <GradientStop Color="#D7A548" Offset="1"/>
                            </LinearGradientBrush>
                        </Setter.Value>
                    </Setter>
                </DataTrigger>
                <MultiDataTrigger>
                    <MultiDataTrigger.Conditions>
                        <Condition Binding="{Binding Favorite}" Value="False"/>
                        <Condition Binding="{Binding RelativeSource={RelativeSource AncestorType=ComboBoxItem}}" Value="{x:Null}"/>
                    </MultiDataTrigger.Conditions>
                    <Setter TargetName="StarHit" Property="Visibility" Value="Hidden"/>
                </MultiDataTrigger>
            </DataTemplate.Triggers>
        </DataTemplate>
        """.Replace("STAR_GEOMETRY", StarGeometry));

    /// <summary>15×15 の枠に収めた横幅 13.6 の五角の星（上が頂点、内側の半径は外側の 0.42 倍）</summary>
    const string StarGeometry = "M7.50,1.03 L9.27,5.75 L14.30,5.97 L10.36,9.11 L11.70,13.97 L7.50,11.19 L3.30,13.97 L4.64,9.11 L0.70,5.97 L5.73,5.75 Z";

    void SavePreset()
    {
        if (_cp == null || _owner == null || _entry == null) return;
        var name = InputDialog.Ask(this, "プリセットを保存", "プリセットの名前", SelectedPresetName ?? "");
        if (string.IsNullOrEmpty(name)) return;
        var exists = CurrentSet?.Presets.Any(p => p.Name == name) == true;
        if (exists && MessageBox.Show(Window.GetWindow(this), $"「{name}」を上書きしますか？", "高速PSD立ち絵", MessageBoxButton.OKCancel) != MessageBoxResult.OK) return;
        var overrides = _owner.GetOverrides().Clone();
        EditorContext.UpdateSet(_cp, s =>
        {
            // 上書きのときは、お気に入りの印を引き継ぐ
            // 上書きのときは、お気に入りの印と、選んだときのルールの指定（標準から取り込んだもの）を引き継ぐ
            var old = s.Presets.FirstOrDefault(p => p.Name == name);
            s.Presets.RemoveAll(p => p.Name == name);
            s.Presets.Add(new Preset
            {
                Name = name, Overrides = overrides, Favorite = old?.Favorite ?? false,
                AsteriskRule = old?.AsteriskRule, ExclamationRule = old?.ExclamationRule,
            });
        });
        Refresh();
    }

    void RenamePreset()
    {
        if (_cp == null || SelectedPresetName is not { } name) return;
        var newName = InputDialog.Ask(this, "プリセットの名前変更", "新しい名前", name);
        if (string.IsNullOrEmpty(newName) || newName == name) return;
        EditorContext.UpdateSet(_cp, s =>
        {
            if (s.Presets.Any(p => p.Name == newName)) return;
            var p = s.Presets.FirstOrDefault(p => p.Name == name);
            if (p != null) p.Name = newName;
        });
        Refresh();
    }

    void DeletePreset()
    {
        if (_cp == null || SelectedPresetName is not { } name) return;
        if (MessageBox.Show(Window.GetWindow(this), $"プリセット「{name}」を削除しますか？\n（このプリセットを使ったアイテムの表示は変わりません）", "高速PSD立ち絵", MessageBoxButton.OKCancel) != MessageBoxResult.OK) return;
        EditorContext.UpdateSet(_cp, s => s.Presets.RemoveAll(p => p.Name == name));
        Refresh();
    }

    // ------------------------------------------------------------------
    // スライダー
    // ------------------------------------------------------------------

    string _sliderSignature = "";

    void RefreshSliders(PsdFile psd, SettingSet? set, VisibilityState state)
    {
        var groups = (set?.SliderGroups ?? []).Where(k => k.Length == 0 || psd.ByKey.ContainsKey(k)).ToList();
        var sig = string.Join("\n", groups);
        if (sig != _sliderSignature)
        {
            _sliderSignature = sig;
            _sliderPanel.Children.Clear();
            if (groups.Count == 0)
                _sliderPanel.Children.Add(new TextBlock { Text = "スライダー化したフォルダはありません。\n「レイヤー」画面でフォルダを右クリック →「スライダー化」で追加できます。", TextWrapping = TextWrapping.Wrap, Opacity = 0.8 });
            foreach (var key in groups) _sliderPanel.Children.Add(CreateSliderRow(psd, key));
        }
        var favorites = set?.SliderFavorites.ToHashSet() ?? [];
        foreach (var row in _sliderPanel.Children.OfType<SliderRow>()) row.Update(psd, state, Rules, favorites, ThumbOf);
    }

    /// <summary>サムネイルが届いたら、スライダーのプルダウンの画像も入れ直す</summary>
    void ApplySliderThumbnails()
    {
        foreach (var row in _sliderPanel.Children.OfType<SliderRow>()) row.RefreshThumbnails(ThumbOf);
    }

    SliderRow CreateSliderRow(PsdFile psd, string groupKey)
    {
        var row = new SliderRow(groupKey, psd.ByKey.TryGetValue(groupKey, out var g) ? g.Name : "（最上位）");
        if (_choiceItemStyle != null) row.SetItemStyle(_choiceItemStyle);
        row.ValueCommitted += index =>
        {
            if (_owner == null || _entry == null) return;
            Commit(OverridesEditor.SelectIndex(_owner.GetOverrides(), _entry.Psd, groupKey, index));
        };
        row.VisibilityToggled += visible =>
        {
            if (_owner == null || _entry == null || !_entry.Psd.ByKey.TryGetValue(groupKey, out var group)) return;
            var sliders = CurrentSet?.SliderGroups ?? [];
            Commit(OverridesEditor.SetVisible(_owner.GetOverrides(), _entry.Psd, group, visible, Rules, sliders));
        };
        row.FavoriteToggled += key =>
        {
            if (_cp == null) return;
            Safe("お気に入りの切り替え", () =>
            {
                bool now = false;
                EditorContext.UpdateSet(_cp, s => now = s.ToggleSliderFavorite(key));
                FastPsdLog.Info($"スライダーの差分のお気に入り「{key}」→ {now}");
                QueueRefresh(); // 一覧の並べ替えは、このクリックの処理が終わってから行う
            });
        };
        return row;
    }

    /// <summary>
    /// スライダー化したフォルダ1つ分の行（v1.2.0 で作り直し）。
    /// 広いとき：チェック・フォルダ名・スライダー・番号・差分のプルダウンを1行。
    /// 狭いとき：1行目にチェック・フォルダ名・プルダウン、2行目にスライダー・番号。
    /// さらに狭く、フォルダ名の右にプルダウンが入らないとき：プルダウンも次の行に回して3行。
    /// </summary>
    sealed class SliderRow : Grid
    {
        readonly string _groupKey;
        readonly Slider _slider;
        readonly TextBox _indexBox;
        readonly ComboBox _choiceBox;
        readonly CheckBox _visible;
        readonly TextBlock _title;
        bool _updating;
        /// <summary>番号の欄を入力中（まだ反映していない）。この間は表示を書き換えない</summary>
        bool _typing;
        int _current = -1;
        int _max;
        /// <summary>プルダウンの中身（お気に入りが上。並びが変わったときだけ入れ直す）</summary>
        List<SliderChoice> _choices = [];
        string _choiceSignature = "\u0000";
        /// <summary>星を押したときの差分（離したときに同じ星なら切り替える）</summary>
        SliderChoice? _starPressed;
        public event Action<int>? ValueCommitted;
        public event Action<bool>? VisibilityToggled;
        public event Action<string>? FavoriteToggled;

        /// <summary>1行に並べるときの最小の幅（これより狭いと2行にする）</summary>
        const double WideMinWidth = 520;
        const double ChoiceWidth = 180;
        /// <summary>フォルダ名と同じ行に置くときの、プルダウンの最小の幅（余白を含む）</summary>
        const double ChoiceMinWidth = 80;

        enum RowLayout { Wide, Narrow, ExtraNarrow }

        public SliderRow(string groupKey, string name)
        {
            _groupKey = groupKey;
            Margin = new Thickness(0, 0, 0, 6);
            ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });                       // 0 チェック
            ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });                       // 1 フォルダ名
            ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });  // 2 スライダー
            ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });                       // 3 番号
            ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });                       // 4 プルダウン
            RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            // フォルダ自体の表示・非表示（レイヤー画面のフォルダのチェックと同じ）
            _visible = new CheckBox { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0), ToolTip = "このフォルダを表示する", Visibility = groupKey.Length == 0 ? Visibility.Collapsed : Visibility.Visible };
            _visible.Checked += (_, _) => { if (!_updating) VisibilityToggled?.Invoke(true); };
            _visible.Unchecked += (_, _) => { if (!_updating) VisibilityToggled?.Invoke(false); };
            Children.Add(_visible);
            _title = new TextBlock { Text = name, MaxWidth = 120, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = name, Margin = new Thickness(0, 0, 6, 0) };
            SetColumn(_title, 1);
            Children.Add(_title);
            _slider = new Slider { Minimum = 0, TickFrequency = 1, IsSnapToTickEnabled = true, SmallChange = 1, LargeChange = 1, VerticalAlignment = VerticalAlignment.Center, MinWidth = 60 };
            _slider.ValueChanged += (_, e) => { if (!_updating) ValueCommitted?.Invoke((int)Math.Round(e.NewValue)); };
            Children.Add(_slider);
            // 番号の入力欄（v1.1.0）。上から 0, 1, 2…。Enter か欄から離れたときに反映し、範囲の外は近い端にそろえる。
            // 数字以外が入っているときは枠を赤くするだけ（ダイアログは出さない）。Esc で今の番号に戻す。
            _indexBox = new TextBox
            {
                Width = 36, VerticalAlignment = VerticalAlignment.Center, HorizontalContentAlignment = HorizontalAlignment.Right,
                Margin = new Thickness(6, 0, 0, 0), ToolTip = "番号（上から 0, 1, 2…）を入れて Enter で切り替えます。クリックしてからホイールか上下キーでも増減できます",
            };
            _indexBox.TextChanged += (_, _) =>
            {
                if (_updating) return;
                _typing = true;
                ShowValid(IsValidOrEmpty(_indexBox.Text));
            };
            _indexBox.KeyDown += (_, e) =>
            {
                if (e.Key == System.Windows.Input.Key.Enter) { CommitIndexBox(); e.Handled = true; }
                else if (e.Key == System.Windows.Input.Key.Escape) { _typing = false; ShowIndex(); e.Handled = true; }
            };
            _indexBox.LostKeyboardFocus += (_, _) => CommitIndexBox();
            // YMM4 標準の数値欄と同じ増減の操作。ホイールは、入力中か修飾キーを押しているときだけ働く（それ以外は設定欄のスクロール）
            _indexBox.PreviewMouseWheel += (_, e) =>
            {
                if (e.Delta == 0 || (!_indexBox.IsFocused && System.Windows.Input.Keyboard.Modifiers == System.Windows.Input.ModifierKeys.None)) return;
                StepIndex(Math.Sign(e.Delta));
                e.Handled = true;
            };
            _indexBox.PreviewKeyDown += (_, e) =>
            {
                if (e.Key is not (System.Windows.Input.Key.Up or System.Windows.Input.Key.Down)) return;
                StepIndex(e.Key == System.Windows.Input.Key.Up ? 1 : -1);
                e.Handled = true;
            };
            Children.Add(_indexBox);
            // 差分のプルダウン（v1.2.0）。左から お気に入りの星・サムネイル・名前。お気に入りは一覧の上に並ぶ。
            _choiceBox = new ComboBox
            {
                ItemTemplate = SliderChoiceTemplate(), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 0, 0),
                ToolTip = "選ぶと、その差分に切り替えます。\n名前の左の星をクリックすると、お気に入りとして一覧の上に並びます。",
            };
            _choiceBox.SelectionChanged += (_, _) =>
            {
                if (_updating || _choiceBox.SelectedItem is not SliderChoice c || c.Index == _current) return;
                ValueCommitted?.Invoke(c.Index);
            };
            _choiceBox.PreviewMouseLeftButtonDown += (_, e) =>
            {
                _starPressed = null;
                if (FavoriteStarInList(e.OriginalSource) is not { DataContext: SliderChoice c }) return;
                _starPressed = c;
                e.Handled = true; // 項目の選択・一覧を閉じる動作をさせない
            };
            _choiceBox.PreviewMouseLeftButtonUp += (_, e) =>
            {
                var pressed = _starPressed;
                _starPressed = null;
                if (FavoriteStarInList(e.OriginalSource) is not { DataContext: SliderChoice c }) return;
                e.Handled = true;
                if (pressed == null || pressed.Key != c.Key) return;
                FavoriteToggled?.Invoke(c.Key);
            };
            Children.Add(_choiceBox);

            SizeChanged += (_, _) => ApplyLayout(
                ActualWidth >= WideMinWidth ? RowLayout.Wide
                : ActualWidth - _visible.DesiredSize.Width - _title.DesiredSize.Width >= ChoiceMinWidth ? RowLayout.Narrow
                : RowLayout.ExtraNarrow);
            ApplyLayout(RowLayout.Wide);
        }

        public void SetItemStyle(Style style) => _choiceBox.ItemContainerStyle = style;

        RowLayout? _layout;

        void ApplyLayout(RowLayout layout)
        {
            if (_layout == layout) return;
            _layout = layout;
            bool wide = layout == RowLayout.Wide;
            if (wide)
            {
                Place(_slider, 0, 2, 1);
                Place(_indexBox, 0, 3, 1);
                Place(_choiceBox, 0, 4, 1);
                _choiceBox.Width = ChoiceWidth;
                _choiceBox.Margin = new Thickness(6, 0, 0, 0);
                _slider.Margin = new Thickness(0);
            }
            else
            {
                bool extra = layout == RowLayout.ExtraNarrow;
                if (extra) Place(_choiceBox, 1, 0, 5);
                else Place(_choiceBox, 0, 2, 3);
                _choiceBox.Width = double.NaN;
                _choiceBox.Margin = extra ? new Thickness(0, 4, 0, 0) : new Thickness(6, 0, 0, 0);
                int last = extra ? 2 : 1;
                Place(_slider, last, 0, 3);
                Place(_indexBox, last, 3, 2);
                _indexBox.HorizontalAlignment = HorizontalAlignment.Left;
                _slider.Margin = new Thickness(0, 4, 0, 0);
                _slider.MinWidth = extra ? 0 : 60; // 番号の欄と重ならないようにする
            }
            _indexBox.Margin = new Thickness(6, wide ? 0 : 4, 0, 0);
        }

        static void Place(UIElement e, int row, int column, int span)
        {
            SetRow(e, row); SetColumn(e, column); SetColumnSpan(e, span);
        }

        /// <summary>全角の数字も受け付ける（日本語入力のまま打っても使えるように）</summary>
        static string Normalize(string text) => text.Normalize(System.Text.NormalizationForm.FormKC).Trim();

        static bool IsValidOrEmpty(string text)
        {
            var t = Normalize(text);
            return t.Length == 0 || int.TryParse(t, System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture, out _);
        }

        void ShowValid(bool valid)
        {
            if (valid) _indexBox.ClearValue(Control.BorderBrushProperty);
            else _indexBox.BorderBrush = System.Windows.Media.Brushes.Red;
        }

        void CommitIndexBox()
        {
            if (!_typing) return;
            var t = Normalize(_indexBox.Text);
            if (t.Length == 0) { _typing = false; ShowIndex(); return; } // 空なら今の番号に戻す
            if (!int.TryParse(t, System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture, out var n))
            {
                ShowValid(false); // 赤い枠のまま。反映しない
                return;
            }
            _typing = false;
            n = Math.Clamp(n, 0, _max);
            ShowIndex(n);
            if (n != _current) ValueCommitted?.Invoke(n);
        }

        /// <summary>番号を1つ増減して反映する（Shift を押している間は10ずつ）。direction は 1 か -1</summary>
        void StepIndex(int direction)
        {
            // 入力中でまだ反映していない番号があれば、そこから増減する
            int from = _typing && int.TryParse(Normalize(_indexBox.Text), System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture, out var typed)
                ? Math.Clamp(typed, 0, _max) : _current;
            int step = System.Windows.Input.Keyboard.Modifiers.HasFlag(System.Windows.Input.ModifierKeys.Shift) ? 10 : 1;
            int n = Math.Clamp(from + step * direction, 0, _max);
            _typing = false;
            ShowIndex(n);
            if (n != _current) ValueCommitted?.Invoke(n);
        }

        void ShowIndex(int? index = null)
        {
            _updating = true;
            try
            {
                int i = index ?? _current;
                _indexBox.Text = i >= 0 ? i.ToString(System.Globalization.CultureInfo.InvariantCulture) : "";
                ShowValid(true);
            }
            finally { _updating = false; }
        }

        public void Update(PsdFile psd, VisibilityState state, RuleOptions rules, IReadOnlySet<string> favorites, Func<PsdLayer, ImageSource?> thumb)
        {
            var group = _groupKey.Length == 0 ? null : psd.ByKey[_groupKey];
            var children = group?.Children ?? psd.Roots;
            int idx = OverridesEditor.SelectedIndex(psd, state, _groupKey);
            _current = idx;
            _max = Math.Max(0, children.Count - 1);
            _updating = true;
            try
            {
                _slider.Maximum = _max;
                _slider.Value = Math.Max(0, idx);
                if (group != null)
                {
                    _visible.IsChecked = state.Visible[group.Index];
                    _visible.IsEnabled = !(rules.Exclamation && group.Name.StartsWith('!')); // 「!」は常に表示
                }
                UpdateChoices(children, favorites, thumb);
                _choiceBox.SelectedItem = _choices.FirstOrDefault(c => c.Index == idx);
            }
            finally { _updating = false; }
            if (!_typing) ShowIndex();
            _indexBox.IsEnabled = children.Count > 0;
            _choiceBox.IsEnabled = children.Count > 0;
            // フォルダ（または親フォルダ）が非表示のときは、名前とスライダーを薄く表示する（チェックはそのまま）
            double o = group == null || state.EffectiveVisible[group.Index] ? 1.0 : 0.45;
            _title.Opacity = o; _slider.Opacity = o; _choiceBox.Opacity = o; _indexBox.Opacity = o;
            _choiceBox.ToolTip = (idx >= 0 ? children[idx].Name : "（なし）") + "\n選ぶと、その差分に切り替えます。名前の左の星をクリックすると、お気に入りとして一覧の上に並びます。";
        }

        /// <summary>プルダウンの中身を作る。お気に入りが上（お気に入り同士・それ以外同士は PSD の順）。</summary>
        void UpdateChoices(IReadOnlyList<PsdLayer> children, IReadOnlySet<string> favorites, Func<PsdLayer, ImageSource?> thumb)
        {
            var ordered = children.Select((l, i) => (Layer: l, Index: i, Fav: favorites.Contains(l.Key)))
                .OrderBy(x => x.Fav ? 0 : 1).ThenBy(x => x.Index).ToList();
            var sig = string.Join("\n", ordered.Select(x => $"{x.Layer.Key}\t{x.Fav}"));
            if (sig == _choiceSignature) return;
            _choiceSignature = sig;
            bool wasOpen = _choiceBox.IsDropDownOpen;
            _choices = ordered.Select(x => new SliderChoice
            {
                Key = x.Layer.Key, Name = x.Layer.Name, Index = x.Index, Favorite = x.Fav, IsGroup = x.Layer.IsGroup,
                Layer = x.Layer, Thumbnail = x.Layer.IsGroup ? null : thumb(x.Layer),
            }).ToList();
            _choiceBox.ItemsSource = _choices;
            if (wasOpen && !_choiceBox.IsDropDownOpen) _choiceBox.IsDropDownOpen = true; // 星を切り替えても一覧は開いたまま
        }

        public void RefreshThumbnails(Func<PsdLayer, ImageSource?> thumb)
        {
            foreach (var c in _choices)
                if (!c.IsGroup && c.Thumbnail == null && c.Layer != null) c.Thumbnail = thumb(c.Layer);
        }
    }

    /// <summary>
    /// スライダーの差分のプルダウンの項目（v1.2.0）。プリセットの項目と同じ星の見た目に、サムネイル（フォルダはアイコン）を足したもの。
    /// 閉じた欄では、お気に入りでなければ星を出さない（場所は空けておく）。
    /// </summary>
    static DataTemplate SliderChoiceTemplate() => (DataTemplate)System.Windows.Markup.XamlReader.Parse("""
        <DataTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
            <StackPanel Orientation="Horizontal">
                <Border x:Name="StarHit" Tag="FavoriteStar" Background="Transparent" Margin="-4,-4,2,-4" Padding="4" VerticalAlignment="Center">
                    <Path x:Name="Star" Width="15" Height="15" Stretch="None" SnapsToDevicePixels="False"
                          Data="STAR_GEOMETRY"
                          Fill="{DynamicResource {x:Static SystemColors.ControlTextBrushKey}}"/>
                </Border>
                <TextBlock x:Name="FolderIcon" Text="&#xE8B7;" FontFamily="Segoe MDL2 Assets" VerticalAlignment="Center" Margin="0,0,4,0" Visibility="Collapsed"/>
                <Image x:Name="Thumb" Source="{Binding Thumbnail}" MaxWidth="44" Height="22" Stretch="Uniform" Margin="0,0,4,0" RenderOptions.BitmapScalingMode="HighQuality"/>
                <TextBlock Text="{Binding Name}" VerticalAlignment="Center"/>
            </StackPanel>
            <DataTemplate.Triggers>
                <DataTrigger Binding="{Binding IsGroup}" Value="True">
                    <Setter TargetName="FolderIcon" Property="Visibility" Value="Visible"/>
                    <Setter TargetName="Thumb" Property="Visibility" Value="Collapsed"/>
                </DataTrigger>
                <DataTrigger Binding="{Binding Favorite}" Value="True">
                    <Setter TargetName="Star" Property="Fill">
                        <Setter.Value>
                            <LinearGradientBrush StartPoint="0,0" EndPoint="0,1">
                                <GradientStop Color="#FFE061" Offset="0"/>
                                <GradientStop Color="#D7A548" Offset="1"/>
                            </LinearGradientBrush>
                        </Setter.Value>
                    </Setter>
                </DataTrigger>
                <MultiDataTrigger>
                    <MultiDataTrigger.Conditions>
                        <Condition Binding="{Binding Favorite}" Value="False"/>
                        <Condition Binding="{Binding RelativeSource={RelativeSource AncestorType=ComboBoxItem}}" Value="{x:Null}"/>
                    </MultiDataTrigger.Conditions>
                    <Setter TargetName="StarHit" Property="Visibility" Value="Hidden"/>
                </MultiDataTrigger>
            </DataTemplate.Triggers>
        </DataTemplate>
        """.Replace("STAR_GEOMETRY", StarGeometry));

    // ------------------------------------------------------------------
    // 右クリックメニュー
    // ------------------------------------------------------------------

    void OnContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        var menu = _tree.ContextMenu!;
        menu.Items.Clear();
        if (_rightWheelUsed && e.CursorLeft >= 0) { _rightWheelUsed = false; e.Handled = true; return; }
        var vm = FindNode(e.OriginalSource as DependencyObject);
        if (vm == null || _cp == null || _entry == null) { e.Handled = true; return; }
        var layer = vm.Layer;
        var set = CurrentSet;

        if (layer.IsGroup)
        {
            bool isSlider = set?.SliderGroups.Contains(layer.Key) == true;
            menu.Items.Add(MenuItem(isSlider ? "スライダー化を解除" : "スライダー化", () =>
                EditorContext.UpdateSet(_cp, s =>
                {
                    if (!s.SliderGroups.Remove(layer.Key)) s.SliderGroups.Add(layer.Key);
                })));
            menu.Items.Add(new Separator());
        }

        var lip = set?.LipSyncs.FirstOrDefault(s => s.TargetKey == layer.Key);
        var blink = set?.Blinks.FirstOrDefault(s => s.TargetKey == layer.Key);
        menu.Items.Add(MenuItem(lip == null ? "口パクを設定…" : "口パクの設定を変更…", () => SetupFrames(layer, false)));
        if (lip != null) menu.Items.Add(MenuItem("口パクの設定を解除", () => EditorContext.UpdateSet(_cp, s => s.LipSyncs.RemoveAll(x => x.TargetKey == layer.Key))));
        var vowel = set?.VowelLipSyncs.FirstOrDefault(s => s.TargetKey == layer.Key);
        menu.Items.Add(MenuItem(vowel == null ? "母音口パクを設定…" : "母音口パクの設定を変更…", () => SetupVowel(layer)));
        if (vowel != null) menu.Items.Add(MenuItem("母音口パクの設定を解除", () => EditorContext.UpdateSet(_cp, s => s.VowelLipSyncs.RemoveAll(x => x.TargetKey == layer.Key))));
        menu.Items.Add(MenuItem(blink == null ? "目パチを設定…" : "目パチの設定を変更…", () => SetupFrames(layer, true)));
        if (blink != null) menu.Items.Add(MenuItem("目パチの設定を解除", () => EditorContext.UpdateSet(_cp, s => s.Blinks.RemoveAll(x => x.TargetKey == layer.Key))));
    }

    MenuItem MenuItem(string header, Action action)
    {
        var m = new MenuItem { Header = header };
        m.Click += (_, _) => Safe(header.TrimEnd('…'), action);
        return m;
    }

    LayerNodeViewModel? FindNode(DependencyObject? d)
    {
        while (d != null && d is not TreeViewItem) d = d is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d);
        return (d as TreeViewItem)?.DataContext as LayerNodeViewModel;
    }

    void SetupFrames(PsdLayer target, bool blink)
    {
        if (_cp == null || _entry == null) return;
        var set = CurrentSet;
        var lip = set?.LipSyncs.FirstOrDefault(s => s.TargetKey == target.Key);
        var bl = set?.Blinks.FirstOrDefault(s => s.TargetKey == target.Key);
        var dialog = new FrameSetupDialog(_entry.Psd, target, blink ? (bl?.Frames ?? []) : (lip?.Frames ?? []), blink, bl,
            ThumbOf, FlipCounterparts)
        { Owner = Window.GetWindow(this) };
        if (dialog.ShowDialog() != true) return;
        var frames = dialog.Frames;
        EditorContext.UpdateSet(_cp, s =>
        {
            if (blink)
            {
                s.Blinks.RemoveAll(x => x.TargetKey == target.Key);
                s.Blinks.Add(new BlinkSetting
                {
                    TargetKey = target.Key, Frames = frames, FrameLength = dialog.FrameLength,
                    RandomInterval = dialog.RandomInterval, IntervalMinSeconds = dialog.IntervalMin, IntervalMaxSeconds = dialog.IntervalMax,
                    FrameLinks = dialog.FrameLinks,
                });
            }
            else
            {
                s.LipSyncs.RemoveAll(x => x.TargetKey == target.Key);
                s.LipSyncs.Add(new LipSyncSetting { TargetKey = target.Key, Frames = frames });
            }
        });
    }

    void SetupVowel(PsdLayer target)
    {
        if (_cp == null || _entry == null) return;
        var current = CurrentSet?.VowelLipSyncs.FirstOrDefault(s => s.TargetKey == target.Key);
        var dialog = new VowelSetupDialog(_entry.Psd, target, current, ThumbOf, FlipCounterparts) { Owner = Window.GetWindow(this) };
        if (dialog.ShowDialog() != true) return;
        var result = dialog.Result;
        EditorContext.UpdateSet(_cp, s =>
        {
            s.VowelLipSyncs.RemoveAll(x => x.TargetKey == target.Key);
            s.VowelLipSyncs.Add(result);
        });
    }

    ImageSource? ThumbOf(PsdLayer l) => _nodes.TryGetValue(l.Index, out var vm) ? vm.Thumbnail : null;

    // ------------------------------------------------------------------

    static HierarchicalDataTemplate NodeTemplate() => (HierarchicalDataTemplate)System.Windows.Markup.XamlReader.Parse("""
        <HierarchicalDataTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" ItemsSource="{Binding Children}">
          <StackPanel Orientation="Horizontal" Opacity="{Binding RowOpacity}" Margin="{Binding RowMargin}">
            <CheckBox IsChecked="{Binding IsChecked, Mode=TwoWay}" IsEnabled="{Binding IsCheckEnabled}" VerticalAlignment="Center" Margin="0,0,4,0"/>
            <TextBlock Text="&#xE8B7;" FontFamily="Segoe MDL2 Assets" Visibility="{Binding FolderIconVisibility}" VerticalAlignment="Center" Margin="0,0,4,0"/>
            <Image Source="{Binding Thumbnail}" MaxWidth="44" Height="22" Stretch="Uniform" Visibility="{Binding ThumbVisibility}" Margin="0,0,4,0" RenderOptions.BitmapScalingMode="HighQuality"/>
            <TextBlock Text="{Binding Name}" FontWeight="{Binding NameWeight}" VerticalAlignment="Center"/>
            <TextBlock Text="{Binding Badge}" Foreground="#FF6FA8FF" Margin="6,0,0,0" VerticalAlignment="Center"/>
          </StackPanel>
        </HierarchicalDataTemplate>
        """);
}
