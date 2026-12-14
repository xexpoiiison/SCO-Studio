using System.Diagnostics;
using System.Drawing;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using ScoStudio.Core;
using Label = System.Windows.Forms.Label;
using ScoStudio.Core.Compiler;

namespace ScoStudio.App;

internal sealed partial class MainForm : Form
{
    private sealed record Archive(string Label, string Path) { public override string ToString() => Label; }
    private sealed record Script(string Name, Func<byte[]> Read);
    private sealed record Problem(Document Document, Diagnostic Detail)
    {
        public override string ToString() => $"Line {Detail.At.Line}:  {Detail.Message}";
    }

    private const string FunctionHint = "Go to function";

    // Left side
    private readonly ComboBox _archives = new() { DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Top, FlatStyle = FlatStyle.Flat, BackColor = Theme.Input, ForeColor = Theme.Text };
    private readonly TextBox _filter = Input("Filter by name"), _contains = Input("Search inside scripts, then Enter");
    private readonly FlatList _list = new();

    // Right side
    private readonly DocumentTabs _tabs = new();
    private readonly Panel _host = new() { Dock = DockStyle.Fill, BackColor = Theme.Editor };
    private readonly TableLayoutPanel _tools = new() { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 3, BackColor = Theme.Editor, Padding = new Padding(8, 6, 8, 6) };
    private readonly ComboBox _functions = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 170, FlatStyle = FlatStyle.Flat, BackColor = Theme.Bar, ForeColor = Theme.Text, Margin = new Padding(0, 2, 6, 0) };
    private readonly TextBox _find = Input("Find (Ctrl+F)");
    private readonly Button _viewButton, _compileButton, _installButton;
    private readonly Panel _problemPanel = new() { Dock = DockStyle.Bottom, Height = 150, BackColor = Theme.Panel, Visible = false };
    private readonly Label _problemTitle = new() { Dock = DockStyle.Top, AutoSize = false, TextAlign = ContentAlignment.MiddleLeft, ForeColor = Theme.Muted, Padding = new Padding(7, 0, 0, 0) };
    private readonly FlatList _problems = new() { ColourOf = p => ((Problem)p).Detail.IsError ? Theme.Error : Theme.Warning };

    // Bottom
    private readonly ToolStripStatusLabel _status = new() { Spring = true, TextAlign = ContentAlignment.MiddleLeft, ForeColor = Theme.Text };
    private readonly ToolStripStatusLabel _installed = new() { ForeColor = Theme.Muted }, _position = new() { ForeColor = Theme.Muted, AutoSize = false, Width = 130, TextAlign = ContentAlignment.MiddleRight };
    private readonly System.Windows.Forms.Timer _check = new() { Interval = 400 };
    private ToolStripMenuItem _saveItem = null!, _saveAsItem = null!, _closeItem = null!, _exportItem = null!, _compileItem = null!, _installItem = null!, _removeItem = null!, _viewItem = null!;
    private readonly List<ToolStripMenuItem> _editItems = [];

    private readonly List<Document> _documents = [];
    private Document? _active;

    private byte[]? _key;
    private Installer? _installer;
    /// <summary>Where a script can be installed: GTA IV, and each episode that is in the game folder. <see cref="_installer"/> is the chosen one.</summary>
    private readonly List<(string Label, Installer Installer)> _targets = [];
    private readonly ToolStripMenuItem _targetMenu = new("Install &into");
    private NativeHashes _hashes = NativeHashes.Current;
    private List<Script> _scripts = [];
    private HashSet<string>? _matches;   // names left by "search inside", or null when it is off
    private Dictionary<string, string> _decompiled = [];
    private int _request;                // lets a newer click cancel an older one
    private bool _busy;

    public MainForm(string? startPath)
    {
        Text = $"SCO Studio {typeof(MainForm).Assembly.GetName().Version!.ToString(2)}";
        using (var icon = typeof(MainForm).Assembly.GetManifestResourceStream("app.ico")!) Icon = new Icon(icon);
        Font = new Font("Segoe UI", 9f);
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(1320, 820);
        MinimumSize = new Size(860, 480);
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Theme.Panel;
        ForeColor = Theme.Text;
        AllowDrop = true;

        _viewButton = Theme.Button("Show assembly", (_, _) => SwitchView());
        _compileButton = Theme.Button("Save as .sco...", (_, _) => Guard(SaveScript));
        _installButton = Theme.Button("Install in game", (_, _) => Guard(Install));

        var left = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = Padding.Empty };
        left.Controls.AddRange([_functions, _viewButton, _installButton, _compileButton]);
        _tools.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        _tools.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        _tools.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 260));
        _find.Dock = DockStyle.Fill;
        _find.Margin = new Padding(0, 2, 0, 0);
        _tools.Controls.Add(left, 0, 0);
        _tools.Controls.Add(_find, 2, 0);

        _problemPanel.Controls.AddRange([_problems, _problemTitle, new Panel { Dock = DockStyle.Top, Height = 1, BackColor = Theme.Line }]);
        _problemTitle.Height = 26;

        var split = new SplitContainer { Dock = DockStyle.Fill, FixedPanel = FixedPanel.Panel1, SplitterWidth = 4, BackColor = Theme.Line, Size = ClientSize };
        split.Panel1.BackColor = split.Panel2.BackColor = Theme.Panel;
        var search = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 1, Padding = new Padding(10, 10, 10, 8) };
        foreach (Control c in new Control[] { _archives, _filter, _contains }) { c.Dock = DockStyle.Fill; c.Margin = new Padding(0, 0, 0, 6); search.Controls.Add(c); }
        split.Panel1.Controls.AddRange([_list, search]);
        split.Panel2.Controls.AddRange([_host, _problemPanel, _tools, _tabs]);
        split.SplitterDistance = 260;

        var menu = BuildMenu();
        var status = new StatusStrip { BackColor = Theme.Bar, SizingGrip = false, Renderer = new Theme.MenuRenderer() };
        status.Items.AddRange([_status, _installed, _position]);
        Controls.AddRange([split, menu, status]);
        MainMenuStrip = menu;

        _archives.SelectedIndexChanged += (_, _) => Guard(() => LoadArchive(((Archive)_archives.SelectedItem!).Path));
        _filter.TextChanged += (_, _) => RefreshList();
        _list.SelectedIndexChanged += (_, _) => Guard(ShowSelected);
        _list.DoubleClick += (_, _) => { if (_active is { IsPreview: true }) { _active.IsPreview = false; _active.View.Focus(); } };
        _functions.SelectionChangeCommitted += (_, _) => { if (_functions.SelectedItem is string f && f != FunctionHint) { _active?.GoToFunction(f); _active?.View.Focus(); } };
        OnEnter(_find, FindNext);
        OnEnter(_contains, () => Guard(SearchAll));
        _tabs.Chosen += Activate;
        _tabs.CloseAsked += d => Guard(() => CloseDocument(d));
        _problems.DoubleClick += (_, _) => GoToProblem();
        OnEnter(_problems, GoToProblem);
        _check.Tick += (_, _) => { _check.Stop(); if (_active is { IsSource: true } d) CheckSource(d); };
        DragEnter += (_, e) => e.Effect = e.Data!.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        DragDrop += (_, e) => { if (e.Data!.GetData(DataFormats.FileDrop) is string[] files) foreach (string f in files) Guard(() => OpenFile(f)); };
        Shown += (_, _) => Guard(() => Start(startPath));
        Activated += (_, _) => UpdateInstalled();
        Activate(null);
    }

    private static TextBox Input(string hint) => new() { PlaceholderText = hint, BorderStyle = BorderStyle.FixedSingle, BackColor = Theme.Input, ForeColor = Theme.Text };

    private static void OnEnter(Control c, Action action) => c.KeyDown += (_, e) => { if (e.KeyCode == Keys.Enter) { e.Handled = e.SuppressKeyPress = true; action(); } };

    // ---- Menu -------------------------------------------------------------------------------------------------------

    private MenuStrip BuildMenu()
    {
        ToolStripMenuItem Item(string text, Keys keys, Action action, string? shown = null)
        {
            var i = new ToolStripMenuItem(text, null, (_, _) => action()) { ShortcutKeys = keys };
            if (shown is not null) i.ShortcutKeyDisplayString = shown;
            return i;
        }
        // The editor handles these keys itself, so they also keep working as usual in the search boxes.
        ToolStripMenuItem EditItem(string text, string keys, Action<CodeEditor> action)
        {
            var i = new ToolStripMenuItem(text, null, (_, _) => { if (_active is not null) action(_active.View); }) { ShortcutKeyDisplayString = keys };
            _editItems.Add(i);
            return i;
        }
        static ToolStripMenuItem Menu(string text, params ToolStripItem[] items) => new(text, null, items);

        _saveItem = Item("&Save", Keys.Control | Keys.S, () => Guard(async () => { if (_active is { IsSource: true } d) await Save(d, ask: false); }));
        _saveAsItem = Item("Save &as...", Keys.Control | Keys.Shift | Keys.S, () => Guard(async () => { if (_active is not null) await Save(_active, ask: true); }));
        _closeItem = Item("&Close tab", Keys.Control | Keys.W, () => Guard(async () => { if (_active is not null) await CloseDocument(_active); }));
        _exportItem = Item("Save all &game scripts as text...", Keys.None, () => Guard(ExportAll));
        _compileItem = Item("Save as .&sco...", Keys.F6, () => Guard(SaveScript));
        _installItem = Item("&Install in game", Keys.F5, () => Guard(Install));
        _removeItem = Item("&Remove from game", Keys.None, () => Guard(Remove));
        _viewItem = Item("Show &assembly", Keys.F4, SwitchView);

        var menu = new MenuStrip { Renderer = new Theme.MenuRenderer(), BackColor = Theme.Bar, ForeColor = Theme.Text, Padding = new Padding(6, 3, 0, 3) };
        menu.Items.AddRange([
            Menu("&File",
                Menu("&New",
                    Item("&Empty script", Keys.Control | Keys.N, () => NewFrom("empty", "untitled.ivs")),
                    Item("&Starter menu", Keys.None, () => NewFrom("starter", "starter.ivs"))),
                Item("&Open...", Keys.Control | Keys.O, () => Guard(PickFile)), new ToolStripSeparator(),
                _saveItem, _saveAsItem, _closeItem, new ToolStripSeparator(),
                Item("Game &folder...", Keys.None, () => Guard(PickGame)), _exportItem, new ToolStripSeparator(),
                Item("E&xit", Keys.None, Close, "Alt+F4")),
            Menu("&Edit",
                EditItem("&Undo", "Ctrl+Z", e => e.Undo()), EditItem("&Redo", "Ctrl+Y", e => e.Redo()), new ToolStripSeparator(),
                EditItem("Cu&t", "Ctrl+X", e => e.Cut()), EditItem("&Copy", "Ctrl+C", e => e.Copy()), EditItem("&Paste", "Ctrl+V", e => e.Paste()),
                EditItem("Select &all", "Ctrl+A", e => e.SelectAll()), new ToolStripSeparator(),
                Item("&Find", Keys.Control | Keys.F, () => { if (_active is { View: { HasSelection: true } v } && !v.SelectedText.Contains('\n')) _find.Text = v.SelectedText; _find.Focus(); _find.SelectAll(); }),
                Item("Find &next", Keys.F3, FindNext)),
            Menu("&Script", _installItem, _removeItem, _targetMenu, new ToolStripSeparator(), _compileItem, new ToolStripSeparator(), _viewItem),
            Menu("&Help", Item("&Language guide", Keys.F1, ShowGuide))]);
        return menu;
    }

    private void ShowGuide()
    {
        if (_documents.FirstOrDefault(d => d.Title == "Language guide") is { } open) { Activate(open); return; }
        Add(Document.Help("Language guide", Resource("language.md")));
    }

    private static string Resource(string name)
    {
        using var reader = new StreamReader(typeof(MainForm).Assembly.GetManifestResourceStream(name)!);
        return reader.ReadToEnd();
    }

    private void NewFrom(string template, string title) => Add(Document.Source(title, null, Resource(template + ".ivs")));

    // ---- Documents --------------------------------------------------------------------------------------------------

    private void Add(Document d)
    {
        _documents.Add(d);
        foreach (var editor in new[] { d.Code, d.Assembly }.OfType<CodeEditor>())
            editor.CaretMoved += (_, _) => { if (d == _active) UpdateCaret(); };
        d.Code.Edited += (_, _) => { _tabs.Show(_documents, _active); _check.Stop(); _check.Start(); };
        if (d.IsSource) CheckSource(d);
        Activate(d);
    }

    private void Activate(Document? d)
    {
        _active = d;
        _host.SuspendLayout();
        _host.Controls.Clear();
        if (d is not null) _host.Controls.Add(d.View);
        _host.ResumeLayout();
        _tabs.Show(_documents, d);

        _functions.Items.Clear();
        if (d is { IsSource: false, Functions.Count: > 0 })
        {
            _functions.Items.Add(FunctionHint);
            _functions.Items.AddRange([.. d.Functions]);
            _functions.SelectedIndex = 0;
        }
        ShowProblems();
        UpdateCaret();
        UpdateCommands();
        if (d is not null && !_list.Focused) d.View.Focus();
    }

    private async Task<bool> CloseDocument(Document d)
    {
        if (d.IsModified)
        {
            Activate(d);
            int answer = Dialog.Ask(this, "Save changes", $"Save the changes to {d.Title}?", "Save", "Don't save", "Cancel");
            if (answer == 2 || (answer == 0 && !await Save(d, ask: false))) return false;
        }
        int index = _documents.IndexOf(d);
        _documents.Remove(d);
        Activate(_active != d ? _active : _documents.Count == 0 ? null : _documents[Math.Min(index, _documents.Count - 1)]);
        if (!d.IsSource) _list.ClearSelected();
        d.Dispose();
        return true;
    }

    private bool _closing;

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        base.OnFormClosing(e);
        if (_closing || !_documents.Any(d => d.IsModified)) return;
        e.Cancel = true;
        Guard(async () =>
        {
            foreach (var d in _documents.Where(d => d.IsModified).ToList()) if (!await CloseDocument(d)) return;
            _closing = true;
            Close();
        });
    }

    private async Task<bool> Save(Document d, bool ask)
    {
        string? path = d.Path;
        if (ask || path is null)
        {
            string name = d.IsSource ? d.Title : Path.GetFileNameWithoutExtension(d.Title) + (d.ShowsAssembly ? ".asm" : ".txt");
            using var dialog = new SaveFileDialog { FileName = name, Filter = d.IsSource ? "Script source|*.ivs|All files|*.*" : "Text|*.txt;*.asm|All files|*.*" };
            if (dialog.ShowDialog(this) != DialogResult.OK) return false;
            path = dialog.FileName;
        }
        await File.WriteAllTextAsync(path, d.View.Content);
        if (d.IsSource)
        {
            d.Path = path;
            d.Title = Path.GetFileName(path);
            d.Code.MarkSaved();
            _tabs.Show(_documents, _active);
            RememberScript(path);
        }
        _status.Text = $"Saved {path}";
        return true;
    }

    private void SwitchView()
    {
        if (_active?.Assembly is null) return;
        _active.ShowsAssembly = !_active.ShowsAssembly;
        Activate(_active);
        _active?.View.Focus();
    }

    private void FindNext()
    {
        if (_active is null || _find.Text.Length == 0) return;
        _status.Text = _active.View.FindNext(_find.Text) ? "" : $"\"{_find.Text}\" was not found.";
    }

    [GeneratedRegex(@"\b[A-Z][A-Z0-9_]+\b")]
    private static partial Regex NativePattern();

    /// <summary>Shows the cursor position, and what the native under or around it expects.</summary>
    private void UpdateCaret()
    {
        if (_active is null) { _position.Text = ""; return; }
        var (line, column) = _active.View.Caret;
        _position.Text = $"Line {line + 1}, column {column + 1}";
        string text = _active.View.LineText(line);
        var names = NativePattern().Matches(text).Where(m => m.Index <= column && Signatures.Find(m.Value) is not null).ToList();
        // The last native whose brackets are still open at the cursor, or that the cursor touches.
        var at = names.LastOrDefault(m => column <= m.Index + m.Length || text[m.Index..column].Count(c => c == '(') > text[m.Index..column].Count(c => c == ')'));
        if (at is not null) _status.Text = Signatures.Find(at.Value)!.ToString();
        else if (_status.Text?.EndsWith(')') == true && NativePattern().IsMatch(_status.Text)) _status.Text = "";
    }

    private void UpdateCommands()
    {
        bool source = _active is { IsSource: true }, game = _active is { Assembly: not null };
        _tools.Visible = source || game;
        _functions.Visible = _viewButton.Visible = game;
        _compileButton.Visible = source;
        bool installable = source || _active is { Ready: not null };
        _installButton.Visible = installable;
        _viewButton.Text = _viewItem.Text = _active is { ShowsAssembly: true } ? "Show code" : "Show assembly";
        _viewItem.Enabled = game;
        _saveItem.Enabled = _compileItem.Enabled = source;
        _compileButton.Enabled = source;
        _installItem.Enabled = _installButton.Enabled = installable && !_busy && _installer is not null;
        _saveAsItem.Enabled = _closeItem.Enabled = _active is not null;
        _exportItem.Enabled = _contains.Enabled = _archives.Enabled = !_busy && _scripts.Count > 0;
        foreach (var i in _editItems) i.Enabled = _active is not null && (source || i.Text is "&Copy" or "Select &all");
    }

    // ---- Compiling --------------------------------------------------------------------------------------------------

    private void CheckSource(Document d)
    {
        d.Result = ScriptCompiler.Compile(Path.GetFileNameWithoutExtension(d.Title), d.Code.Content, _hashes);
        d.Code.SetMarkers([.. d.Result.Diagnostics.Select(p => new Marker(p.At.Line - 1, p.At.Column - 1, p.IsError))]);
        if (d == _active) ShowProblems();
    }

    private void ShowProblems()
    {
        var found = _active is { IsSource: true, Result: { } r } ? r.Diagnostics : [];
        _problems.Items.Clear();
        _problems.Items.AddRange([.. found.Select(p => new Problem(_active!, p))]);
        int errors = found.Count(p => p.IsError), warnings = found.Count - errors;
        _problemTitle.Text = string.Join(", ", new[] { errors > 0 ? $"{errors} error{(errors == 1 ? "" : "s")}" : "", warnings > 0 ? $"{warnings} warning{(warnings == 1 ? "" : "s")}" : "" }.Where(s => s.Length > 0));
        _problemPanel.Visible = found.Count > 0;
    }

    private void GoToProblem()
    {
        if (_problems.SelectedItem is not Problem p) return;
        p.Document.Code.Show(p.Detail.At.Line - 1, p.Detail.At.Column - 1, 0);
        p.Document.Code.Focus();
    }

    /// <summary>The compiled script, or null after showing the first mistake.</summary>
    private ScoFile? Compile()
    {
        if (_active is not { IsSource: true } d) return null;
        CheckSource(d);
        if (d.Result!.Script is { } script) return script;
        int first = d.Result.Diagnostics.ToList().FindIndex(p => p.IsError);
        _problems.SelectedIndex = first;
        GoToProblem();
        _status.Text = "Fix the errors first.";
        return null;
    }

    private async Task SaveScript()
    {
        if (Compile() is not { } script) return;
        using var dialog = new SaveFileDialog { FileName = script.Name + ".sco", Filter = "GTA IV script|*.sco" };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        await File.WriteAllBytesAsync(dialog.FileName, _key is null ? script.ToPlainBytes() : script.ToEncryptedBytes(_key));
        _status.Text = $"Saved {dialog.FileName} ({script.Code.Length:N0} bytes of code)" + (_key is null ? ". It is not encrypted, because no game folder is set." : "");
    }

    /// <summary>True while the game in the chosen folder is running.</summary>
    private bool GameIsRunning() => Process.GetProcessesByName("GTAIV").Any(p =>
    {
        try { return _installer!.ArchivePath.StartsWith(Path.GetDirectoryName(p.MainModule!.FileName)! + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase); }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException) { return true; } // cannot tell, so play safe
    });

    private async Task Install()
    {
        if (_installer is null) return;
        if ((_active?.Ready is { } ready ? ready.For(_hashes) : Compile()) is not { } script) return;
        if (GameIsRunning()) throw new InvalidDataException("Close GTA IV first. The game keeps its script archive open while it runs.");
        var installer = _installer;
        string? source = _active?.OpenedFrom ?? _active?.Path;
        string? extrasFolder = source is { } p ? Path.Combine(Path.GetDirectoryName(p)!, ExtrasFolder) : null;
        var extras = extrasFolder is not null && Directory.Exists(extrasFolder) ? await Task.Run(() => LoadExtras(extrasFolder, installer.Episode)) : [];
        // The same extra scripts go into every game that is there, so that they can be swapped: as many as the one with the least room allows.
        bool raise = extras.Count > 0 && installer.GameFolder is { } gameFolder && LimitPlugin.CanInstall(gameFolder);
        int? most = raise ? await Task.Run(() => _targets.Min(t => t.Installer.Room(true))) : null;
        string withExtras = extras.Count > 0
            ? $"\n\nIt also adds the scripts in the \"{ExtrasFolder}\" folder next to it, for {script.Name} to start: {(most is { } m ? Math.Min(m, extras.Count) : extras.Count)} of {extras.Count}, as many as every game here has room for. " + (raise
                ? "The game holds 600 scripts, so a small plugin, dinput8.dll, is put in the game folder to let it hold more. GTAIV.exe is not changed. Remove from game takes it out again."
                : "The game holds 600 scripts, its own take some of them, and 10 are kept free. Another mod uses dinput8.dll in the game folder, so the limit cannot be raised.")
            : source is { } where ? $"\n\nNo \"{ExtrasFolder}\" folder was found in {Path.GetDirectoryName(where)}, so no extra scripts are added." : "";
        if (!await Task.Run(() => installer.IsInstalled) && Dialog.Ask(this, "Install in game",
            $"This puts {script.Name} into the script archive of {TargetName}.\n\nIt takes the place of ambDebug, a leftover developer script that does nothing in the released game, and the main script is changed to keep it running." + withExtras +
            "\n\nA backup is kept next to the archive, and Script > Remove from game puts everything back.", "Install", "Cancel") != 0) return;
        await Busy(async () =>
        {
            _status.Text = "Installing...";
            var result = await Task.Run(() => installer.Install(script, extras, most, raise));
            string added = result.Added > 0 ? $" with {result.Added} extra scripts" : "";
            string left = result.Skipped.Count > 0 ? $" {result.Skipped.Count} extra scripts were left out." : "";
            _status.Text = $"{script.Name} is installed{added}.{left} Start GTA IV and load a game.";
            if (result.Warning is { } warning) Dialog.Ask(this, "Too many scripts", warning + "\n\nThe game may not start until that is fixed.", "OK");
            if (result.Skipped.Count > 0)
                Dialog.Ask(this, "Extra scripts left out", $"These cannot be installed:\n\n{string.Join("\n", result.Skipped.Take(40))}{(result.Skipped.Count > 40 ? $"\n...and {result.Skipped.Count - 40} more" : "")}", "OK");
        });
        UpdateInstalled();
    }

    /// <summary>The folder, next to a script, whose scripts are installed with it.</summary>
    internal const string ExtrasFolder = "extra scripts";

    private List<ScoFile> LoadExtras(string folder, string? episode = null)
    {
        // order.txt, when there is one, says which scripts come first, since not all of them may fit in the game. An episode has room
        // for fewer, so order-tbogt.txt or order-tlad.txt, when there is one, is used for it instead.
        string orderFile = episode is not null && File.Exists(Path.Combine(folder, $"order-{episode.ToLowerInvariant()}.txt")) ? $"order-{episode.ToLowerInvariant()}.txt" : "order.txt";
        string[] first = File.Exists(Path.Combine(folder, orderFile)) ? File.ReadAllLines(Path.Combine(folder, orderFile)).Select(l => l.Trim()).Where(l => l.Length > 0).ToArray() : [];
        var files = Directory.GetFiles(folder, "*.sco").Order(StringComparer.OrdinalIgnoreCase).ToList();
        var ordered = first.Select(n => files.FirstOrDefault(f => Path.GetFileNameWithoutExtension(f).Equals(Path.GetFileNameWithoutExtension(n), StringComparison.OrdinalIgnoreCase))).OfType<string>().Concat(files).Distinct();
        var list = new List<ScoFile>();
        foreach (var file in ordered)
            list.Add(ScoFile.Load(Path.GetFileName(file), File.ReadAllBytes(file), _key));
        return list;
    }

    private async Task Remove()
    {
        if (_installer is null) return;
        if (GameIsRunning()) throw new InvalidDataException("Close GTA IV first. The game keeps its script archive open while it runs.");
        var installer = _installer;
        await Busy(async () =>
        {
            await Task.Run(installer.Uninstall);
            _status.Text = "Removed. The game's original scripts are back.";
        });
        UpdateInstalled();
    }

    private void UpdateInstalled()
    {
        bool installed = false, outdated = false;
        try { installed = _installer?.IsInstalled == true; outdated = installed && _installer!.IsOutdated; }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException) { /* busy or changed: shown as not installed until the next check */ }
        _installed.Text = outdated ? $"The script in {TargetName} needs to be installed again" : installed ? $"Script installed in {TargetName}" : "";
        _installed.ForeColor = outdated ? Theme.Warning : Theme.Muted;
        _removeItem.Enabled = installed && !_busy;
    }

    // ---- Opening ----------------------------------------------------------------------------------------------------

    private async Task Start(string? path)
    {
        if (path is not null) await OpenFile(path);
        else if (LastScript() is { } last) await OpenFile(last);
        else NewFrom("starter", "starter.ivs");
        string? game = FindGame();
        if (game is not null) await OpenGame(game);
        else _status.Text = "GTA IV was not found. Choose its folder with File > Game folder.";
    }

    // The script that was opened or saved last comes back the next time.
    internal static string MemoryFile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ScoStudio", "last-script.txt");

    private static string? LastScript()
    {
        try { return File.ReadAllText(MemoryFile) is { Length: > 0 } path && File.Exists(path) ? path : null; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    private static void RememberScript(string path)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(MemoryFile)!);
            File.WriteAllText(MemoryFile, Path.GetFullPath(path));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* only a convenience */ }
    }

    private static string? FindGame()
    {
        var candidates = new List<string?>();
        using (var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\WOW6432Node\Rockstar Games\Grand Theft Auto IV"))
            candidates.Add(key?.GetValue("InstallFolder") as string);
        using (var key = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam"))
            if (key?.GetValue("SteamPath") is string steam) candidates.Add(Path.Combine(steam, @"steamapps\common\Grand Theft Auto IV\GTAIV"));
        return candidates.FirstOrDefault(c => c is not null && File.Exists(Path.Combine(c, "GTAIV.exe")));
    }

    /// <summary>Lists GTA IV and the episodes whose scripts can be installed into, in the Script menu.</summary>
    private void FillTargets(string folder, byte[] key, Installer? game)
    {
        _targets.Clear();
        if (game is not null) _targets.Add(("GTA IV", game));
        foreach (var (name, label) in new[] { ("TBoGT", "The Ballad of Gay Tony"), ("TLAD", "The Lost and Damned") })
        {
            if (!File.Exists(Path.Combine(folder, name, "common", "data", "cdimages", "script.img"))) continue;
            try { _targets.Add((label, new Installer(folder, key, name))); }
            catch (Exception e) when (e is IOException or InvalidDataException) { /* this episode cannot take a script */ }
        }
        _targetMenu.DropDownItems.Clear();
        foreach (var (label, target) in _targets)
        {
            var item = new ToolStripMenuItem(label) { Checked = target == _installer, CheckOnClick = false };
            item.Click += (_, _) => { _installer = target; foreach (ToolStripMenuItem i in _targetMenu.DropDownItems) i.Checked = i == item; UpdateInstalled(); UpdateCommands(); };
            _targetMenu.DropDownItems.Add(item);
        }
        _targetMenu.Visible = _targets.Count > 1;
    }

    private string TargetName => _targets.FirstOrDefault(t => t.Installer == _installer).Label ?? "GTA IV";

    private async Task PickGame()
    {
        using var dialog = new FolderBrowserDialog { Description = "Choose the folder that contains GTAIV.exe", UseDescriptionForTitle = true };
        if (dialog.ShowDialog(this) == DialogResult.OK) await OpenGame(dialog.SelectedPath);
    }

    private async Task OpenGame(string folder)
    {
        if (!File.Exists(Path.Combine(folder, "GTAIV.exe")) && File.Exists(Path.Combine(folder, "GTAIV", "GTAIV.exe"))) folder = Path.Combine(folder, "GTAIV");
        string exe = Path.Combine(folder, "GTAIV.exe");
        if (!File.Exists(exe)) throw new InvalidDataException("GTAIV.exe is not in that folder.");

        _status.Text = "Reading the game...";
        var key = await Task.Run(() => GameKey.FromExe(exe));
        Installer? installer = null;
        string note = "";
        try
        {
            installer = await Task.Run(() => new Installer(folder, key));
            _hashes = await Task.Run(() => installer.Hashes);
        }
        catch (Exception e) when (e is IOException or InvalidDataException)
        {
            // The game's scripts can still be read; only installing is off.
            (installer, note) = (null, $" Installing is not available: {e.Message}");
        }
        (_key, _installer) = (key, installer);
        FillTargets(folder, key, installer);
        _archives.Items.Clear();
        foreach (string path in ScriptSource.FindArchives(folder))
        {
            string part = Path.GetRelativePath(folder, path).Split(Path.DirectorySeparatorChar)[0];
            string game = part switch { "TLAD" => "The Lost and Damned", "TBoGT" => "The Ballad of Gay Tony", _ => "GTA IV" };
            _archives.Items.Add(new Archive(game + (path.Contains("network") ? " (multiplayer)" : ""), path));
        }
        foreach (var d in _documents.Where(d => d.IsSource)) CheckSource(d);
        UpdateInstalled();
        if (_archives.Items.Count > 0) _archives.SelectedIndex = 0;
        if (note.Length > 0) _status.Text = note.Trim();
        UpdateCommands();
    }

    private async Task PickFile()
    {
        using var dialog = new OpenFileDialog { Filter = "Scripts|*.ivs;*.sco;*.img|All files|*.*", Multiselect = true };
        if (dialog.ShowDialog(this) == DialogResult.OK) foreach (string f in dialog.FileNames) await OpenFile(f);
    }

    private async Task OpenFile(string path)
    {
        string name = Path.GetFileName(path);
        switch (Path.GetExtension(path).ToLowerInvariant())
        {
            case ".img": await LoadArchive(path); break;
            case ".sco": await ShowScript(new Script(name, () => File.ReadAllBytes(path)), preview: false, fromFile: true, filePath: path); break;
            default:
                if (_documents.FirstOrDefault(d => string.Equals(d.Path, path, StringComparison.OrdinalIgnoreCase)) is { } open) { Activate(open); break; }
                string text = await File.ReadAllTextAsync(path);
                if (text.Contains('\0')) throw new InvalidDataException($"{name} is not a text file.");
                Add(Document.Source(name, path, text));
                RememberScript(path);
                break;
        }
    }

    private async Task LoadArchive(string path)
    {
        var key = _key;
        var archive = await Task.Run(() => ImgArchive.Open(path, key));
        _request++;
        _scripts = archive.Entries.Where(ScriptSource.IsScript).OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase).Select(e => new Script(e.Name, () => archive.Read(e))).ToList();
        _decompiled = [];
        _matches = null;
        _filter.Clear();
        _contains.Clear();
        RefreshList();
        UpdateCommands();
        _status.Text = $"{_scripts.Count} scripts in {Path.GetFileName(path)}";
    }

    private void RefreshList()
    {
        _list.BeginUpdate();
        _list.Items.Clear();
        foreach (var s in _scripts)
            if (s.Name.Contains(_filter.Text.Trim(), StringComparison.OrdinalIgnoreCase) && _matches?.Contains(s.Name) != false) _list.Items.Add(s.Name);
        _list.EndUpdate();
    }

    // ---- Game scripts -----------------------------------------------------------------------------------------------

    private async Task ShowSelected()
    {
        if (_list.SelectedItem is not string name) return;
        await ShowScript(_scripts.First(s => s.Name == name), preview: true);
        if (_matches is not null && _active is { IsSource: false } d && _contains.Text.Length > 0) { _find.Text = _contains.Text; d.Code.FindNext(_find.Text); }
    }

    private async Task ShowScript(Script script, bool preview, bool fromFile = false, string? filePath = null)
    {
        int request = ++_request;
        var key = _key;
        _status.Text = $"Decompiling {script.Name}...";
        var (sco, result, assembly) = await Task.Run(() =>
        {
            var sco = ScoFile.Load(script.Name, script.Read(), key);
            return (sco, Decompiler.Run(sco), Disassembler.Run(sco));
        });
        if (request != _request) return;

        var d = preview ? _documents.FirstOrDefault(x => x.IsPreview) : null;
        bool isNew = d is null;
        d ??= Document.Game(script.Name);
        d.IsPreview = preview;
        d.Ready = fromFile ? sco : null;
        d.OpenedFrom = fromFile ? filePath : null;
        d.LoadGame(script.Name, result, assembly);
        if (isNew) Add(d); else Activate(d);
        _status.Text = $"{script.Name}: {result.Functions.Count} functions" + (result.Problems.Count > 0 ? $", {result.Problems.Count} warnings (listed at the top)" : "");
    }

    /// <summary>Narrows the list to scripts whose code contains some text, such as a native's name.</summary>
    private async Task SearchAll()
    {
        string text = _contains.Text;
        if (text.Length == 0) { _matches = null; RefreshList(); _status.Text = ""; return; }
        await Busy(async () =>
        {
            await DecompileAll();
            _matches = _decompiled.Where(d => d.Value.Contains(text, StringComparison.OrdinalIgnoreCase)).Select(d => d.Key).ToHashSet();
            RefreshList();
            _status.Text = $"{_matches.Count} scripts contain \"{text}\". Clear the box and press Enter to list them all again.";
        });
        _contains.Focus();
    }

    private async Task<int> DecompileAll()
    {
        if (_decompiled.Count == _scripts.Count) return 0;
        var scripts = _scripts;
        var key = _key;
        int failed = 0;
        var done = new Dictionary<string, string>();
        var progress = new Progress<int>(n => { if (_busy && _decompiled.Count == 0) _status.Text = $"Reading script {n} of {scripts.Count}..."; });
        await Task.Run(() =>
        {
            foreach (var s in scripts)
            {
                try { done[s.Name] = Decompiler.Run(ScoFile.Load(s.Name, s.Read(), key)).Text; }
                catch (InvalidDataException e) { done[s.Name] = $"// {s.Name} could not be decompiled: {e.Message}{Environment.NewLine}"; failed++; }
                ((IProgress<int>)progress).Report(done.Count);
            }
        });
        if (ReferenceEquals(scripts, _scripts)) _decompiled = done;
        return failed;
    }

    private async Task ExportAll()
    {
        using var dialog = new FolderBrowserDialog { Description = "Choose a folder for the decompiled scripts", UseDescriptionForTitle = true };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        await Busy(async () =>
        {
            int failed = await DecompileAll();
            foreach (var (name, text) in _decompiled)
                await File.WriteAllTextAsync(Path.Combine(dialog.SelectedPath, Path.GetFileNameWithoutExtension(name) + ".txt"), text);
            _status.Text = $"Saved {_decompiled.Count} scripts to {dialog.SelectedPath}" + (failed > 0 ? $" ({failed} could not be decompiled)" : "");
        });
    }

    // ---- Plumbing ---------------------------------------------------------------------------------------------------

    private async Task Busy(Func<Task> work)
    {
        _busy = true;
        UpdateCommands();
        try { await work(); }
        finally { _busy = false; UpdateCommands(); }
    }

    private async void Guard(Func<Task> work)
    {
        try { await work(); }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            _status.Text = "";
            Dialog.Ask(this, "SCO Studio", e.Message, "Close");
        }
    }
}
