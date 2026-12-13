using System.Drawing;
using ScoStudio.Core;
using Label = System.Windows.Forms.Label;
using ScoStudio.Core.Compiler;

namespace ScoStudio.App;

/// <summary>One open tab: a script of ours being edited, a script from the game, or a page of help.</summary>
internal sealed class Document : IDisposable
{
    public static readonly IReadOnlyList<string> NativeNames = [.. Signatures.All.Select(s => s.Name).Order(StringComparer.Ordinal)];

    public string Title { get; set; }
    /// <summary>The file of a script of ours, or null until it is saved.</summary>
    public string? Path { get; set; }
    public bool IsSource { get; }
    /// <summary>Replaced by the next game script that is opened.</summary>
    public bool IsPreview { get; set; }
    public CodeEditor Code { get; }
    /// <summary>The raw instructions of a game script.</summary>
    public CodeEditor? Assembly { get; }
    public bool ShowsAssembly { get; set; }
    /// <summary>A ready-made script opened from a file. It can be installed as it is.</summary>
    public ScoFile? Ready { get; set; }
    /// <summary>The compiled script file this tab was opened from, so that the folder next to it can be found.</summary>
    public string? OpenedFrom { get; set; }
    public IReadOnlyList<string> Functions { get; private set; } = [];
    public CompileResult? Result { get; set; }

    public bool IsModified => IsSource && Code.IsModified;
    public CodeEditor View => ShowsAssembly && Assembly is not null ? Assembly : Code;

    private Document(string title, bool isSource, bool hasAssembly, bool plain = false)
    {
        Title = title;
        IsSource = isSource;
        Code = new CodeEditor { ReadOnly = !isSource, Plain = plain, Words = isSource ? NativeNames : [] };
        if (hasAssembly) Assembly = new CodeEditor { ReadOnly = true };
    }

    public static Document Source(string title, string? path, string text)
    {
        var d = new Document(title, isSource: true, hasAssembly: false) { Path = path };
        d.Code.Load(text);
        return d;
    }

    public static Document Help(string title, string text)
    {
        var d = new Document(title, isSource: false, hasAssembly: false, plain: true);
        d.Code.Load(text);
        return d;
    }

    public static Document Game(string title) => new(title, isSource: false, hasAssembly: true) { IsPreview = true };

    public void LoadGame(string title, DecompileResult code, string assembly)
    {
        Title = title;
        Code.Load(code.Text);
        Assembly!.Load(assembly);
        Functions = [.. code.Functions.Select(f => f.Name)];
    }

    /// <summary>Scrolls to the start of a function in whichever view is showing.</summary>
    public void GoToFunction(string name)
    {
        // A definition starts its own line; a call is indented or ends with a semicolon.
        if (View == Code) Code.GoToLine(l => l.Contains($" {name}(") && l[0] is not (' ' or '/') && l.EndsWith(')'));
        else Assembly!.GoToLine(l => l == (name == "main" ? "sub_0:" : name + ":"));
    }

    public void Dispose()
    {
        Code.Dispose();
        Assembly?.Dispose();
    }
}

/// <summary>A message box that matches the rest of the window.</summary>
internal static class Dialog
{
    public static int Ask(IWin32Window owner, string title, string text, params string[] buttons)
    {
        using var form = new Form
        {
            Text = title, FormBorderStyle = FormBorderStyle.FixedDialog, StartPosition = FormStartPosition.CenterParent, MinimizeBox = false, MaximizeBox = false,
            ShowInTaskbar = false, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, BackColor = Theme.Panel, ForeColor = Theme.Text, Font = ((Control)owner).Font,
        };
        int chosen = buttons.Length - 1;
        var row = new FlowLayoutPanel { FlowDirection = FlowDirection.RightToLeft, AutoSize = true, Dock = DockStyle.Fill, Margin = new Padding(0, 18, 0, 0) };
        for (int i = buttons.Length - 1; i >= 0; i--)
        {
            int index = i;
            var b = Theme.Button(buttons[i], (_, _) => { chosen = index; form.Close(); });
            b.TabStop = true;
            b.Margin = new Padding(6, 0, 0, 0);
            row.Controls.Add(b);
            if (i == 0) { form.AcceptButton = b; form.Shown += (_, _) => b.Focus(); }
            if (i == buttons.Length - 1) form.CancelButton = b;
        }
        var layout = new TableLayoutPanel { AutoSize = true, ColumnCount = 1, Padding = new Padding(18) };
        layout.Controls.Add(new Label { Text = text, AutoSize = true, MaximumSize = new Size(460, 0) });
        layout.Controls.Add(row);
        form.Controls.Add(layout);
        form.ShowDialog(owner);
        return chosen;
    }
}
