using System.Drawing;
using System.Reflection;
using ScoStudio.App;
using ScoStudio.Core;

namespace ScoStudio.AppTests;

/// <summary>Drives the real window, off the screen. Usage: dotnet run --project tests/App -- [GTAIV folder] [folder for pictures]</summary>
/// <remarks>The game folder is only read: installing is tried on a copy of its script archive.</remarks>
internal static class Program
{
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;
    private static readonly List<string> Failures = [];
    private static int _passed;
    private static string? _pictures;

    [STAThread]
    private static int Main(string[] args)
    {
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Application.SetColorMode(SystemColorMode.Dark);
        // There is no Application.Run here, so keep WinForms from dropping its context when a dialog closes.
        WindowsFormsSynchronizationContext.AutoInstall = false;
        SynchronizationContext.SetSynchronizationContext(new WindowsFormsSynchronizationContext());
        _pictures = args.ElementAtOrDefault(1);

        Editor();
        if (args.Length > 0) Window(args[0]);
        else Console.WriteLine("The main window was not tested. Add the GTAIV folder to the command.");

        foreach (string f in Failures) Console.WriteLine("FAILED " + f);
        Console.WriteLine($"{_passed} passed, {Failures.Count} failed");
        return Failures.Count == 0 ? 0 : 1;
    }

    private static void Check(string name, Action test)
    {
        try { test(); _passed++; }
        catch (Exception e) { Failures.Add($"{name}: {(e is TargetInvocationException { InnerException: { } i } ? i : e)}"); }
    }

    private static void Equal<T>(T expected, T actual, string what = "result")
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual)) throw new Exception($"{what}: expected [{expected}], got [{actual}]");
    }

    private static object? Call(object o, string method, params object?[] args) =>
        o.GetType().GetMethods(Any).First(m => m.Name == method && m.GetParameters().Length == args.Length).Invoke(o, args);
    private static T Get<T>(object o, string field) => (T)o.GetType().GetField(field, Any)!.GetValue(o)!;
    private static void Press(CodeEditor e, Keys key) => Call(e, "OnKeyDown", new KeyEventArgs(key));
    private static void Type(CodeEditor e, string text) { foreach (char c in text) if (c == '\n') Press(e, Keys.Enter); else Call(e, "OnKeyPress", new KeyPressEventArgs(c)); }
    private static string Text(CodeEditor e) => e.Content.Replace("\r\n", "\n");

    // ---- Editor -----------------------------------------------------------------------------------------------------

    private static void Editor()
    {
        static CodeEditor New(string text = "") { var e = new CodeEditor { Size = new Size(800, 400), Words = Document.NativeNames }; e.Load(text); return e; }

        Check("typing, indentation and braces", () =>
        {
            var e = New();
            Type(e, "if (a)\n{\nb;");
            Press(e, Keys.Escape);
            Type(e, "\n}");
            Equal("if (a)\n{\n    b;\n}", Text(e));
        });
        Check("undo goes word by word and knows the saved state", () =>
        {
            var e = New();
            Type(e, "ab cd");
            Equal(true, e.IsModified);
            e.Undo(); Equal("ab", Text(e));
            e.Undo(); Equal("", Text(e)); Equal(false, e.IsModified);
            e.Redo(); e.Redo(); Equal("ab cd", Text(e));
            e.MarkSaved(); Equal(false, e.IsModified);
            Type(e, "x"); Equal(true, e.IsModified);
            e.Undo(); Equal(false, e.IsModified); Equal("ab cd", Text(e));
            e.Undo(); Type(e, "z"); Equal(true, e.IsModified);
        });
        Check("indenting several lines", () =>
        {
            var e = New("a\n\nb");
            e.SelectAll(); Press(e, Keys.Tab); Equal("    a\n\n    b", Text(e));
            Press(e, Keys.Tab | Keys.Shift); Equal("a\n\nb", Text(e));
        });
        Check("suggestions", () =>
        {
            var e = New();
            using var f = new Form { ShowInTaskbar = false, StartPosition = FormStartPosition.Manual, Location = new Point(-9000, -9000) };
            f.Controls.Add(e); f.Show();
            Type(e, "DRAW_REC"); Press(e, Keys.Enter);
            Equal("DRAW_RECT", Text(e));
        });
        Check("finding wraps around", () =>
        {
            var e = New("one\ntwo\nONE");
            Equal(true, e.FindNext("one")); Equal(0, e.Caret.Line);
            Equal(true, e.FindNext("one")); Equal(2, e.Caret.Line);
            Equal(true, e.FindNext("one")); Equal(0, e.Caret.Line);
            Equal(false, e.FindNext("three"));
        });
        Check("comments over several lines", () =>
        {
            var e = New("a\nb\nc\n\"/*\"\nd");
            List<bool> State() => Get<List<bool>>(e, "_inComment");
            Equal("00000", string.Concat(State().Select(b => b ? 1 : 0)));
            Type(e, "/*"); Equal("01111", string.Concat(State().Select(b => b ? 1 : 0)));
            e.Show(2, 0, 0); Type(e, "*/"); Equal("01100", string.Concat(State().Select(b => b ? 1 : 0)));
        });
        Check("random edits can all be undone and redone", () =>
        {
            for (int seed = 0; seed < 60; seed++)
            {
                var random = new Random(seed);
                string start = "void main()\n{\n    int a = 1; /* x\n y */\n\n}";
                var e = New(start);
                Keys[] keys = [Keys.Left, Keys.Right, Keys.Up, Keys.Down, Keys.Home, Keys.End, Keys.PageDown, Keys.PageUp, Keys.Back, Keys.Delete, Keys.Enter, Keys.Tab];
                for (int i = 0; i < 400; i++)
                {
                    var key = keys[random.Next(keys.Length)];
                    if (random.Next(3) == 0) key |= Keys.Shift;
                    if (random.Next(5) == 0 && (key & Keys.KeyCode) is not (Keys.Tab or Keys.Enter)) key |= Keys.Control;
                    switch (random.Next(12)) { case < 5: Type(e, "ab {}/*\"; "[random.Next(10)].ToString()); break; case 5: e.Undo(); break; case 6: e.Redo(); break; default: Press(e, key); break; }
                    // Comment tracking must match a fresh look at the same text.
                    if (i % 20 == 0) { var fresh = New(Text(e)); Equal(string.Concat(Get<List<bool>>(fresh, "_inComment")), string.Concat(Get<List<bool>>(e, "_inComment")), $"comments, seed {seed}, step {i}"); }
                }
                while (Get<System.Collections.ICollection>(e, "_redo").Count > 0) e.Redo();
                string end = Text(e);
                while (Get<System.Collections.ICollection>(e, "_undo").Count > 0) e.Undo();
                Equal(start, Text(e), $"undone, seed {seed}");
                while (Get<System.Collections.ICollection>(e, "_redo").Count > 0) e.Redo();
                Equal(end, Text(e), $"redone, seed {seed}");
            }
        });
    }

    // ---- Window -----------------------------------------------------------------------------------------------------

    private static void Wait(Func<bool> until, string what, int seconds = 60)
    {
        var limit = DateTime.Now.AddSeconds(seconds);
        while (!until())
        {
            if (DateTime.Now > limit) throw new TimeoutException($"waited too long for {what}");
            Application.DoEvents();
            Thread.Sleep(10);
        }
        Application.DoEvents();
    }

    private static void Picture(Form form, string name)
    {
        if (_pictures is null) return;
        Application.DoEvents();
        using var b = new Bitmap(form.Width, form.Height);
        form.DrawToBitmap(b, new Rectangle(Point.Empty, form.Size));
        b.Save(Path.Combine(_pictures, name + ".png"));
    }

    /// <summary>Presses a button in the next message box, after keeping its text.</summary>
    private static Func<string?> Answer(int button, string? picture = null)
    {
        string? seen = null;
        var timer = new System.Windows.Forms.Timer { Interval = 50 };
        timer.Tick += (_, _) =>
        {
            if (Application.OpenForms.Cast<Form>().FirstOrDefault(f => f is not MainForm && f.Modal) is not { } box) return;
            timer.Dispose();
            var layout = box.Controls[0];
            if (picture is not null) Picture(box, picture);
            seen = layout.Controls[0].Text;
            var buttons = layout.Controls[1].Controls.Cast<Button>().Reverse().ToList();
            buttons[button].PerformClick();
        };
        timer.Start();
        return () => seen;
    }

    private static void Window(string game)
    {
        string fake = Directory.CreateTempSubdirectory("scostudio-app-test").FullName, cd = Path.Combine(fake, "common", "data", "cdimages");
        Directory.CreateDirectory(cd);
        File.Copy(Path.Combine(game, "GTAIV.exe"), Path.Combine(fake, "GTAIV.exe"));
        string archive = Path.Combine(cd, "script.img");
        string original = Path.Combine(game, "common", "data", "cdimages", "script.img");
        File.Copy(File.Exists(original + ".scostudio-backup") ? original + ".scostudio-backup" : original, archive);
        byte[] before = File.ReadAllBytes(archive);

        MainForm.MemoryFile = Path.Combine(fake, "last-script.txt");
        using var form = new MainForm(null) { StartPosition = FormStartPosition.Manual, Location = new Point(-9000, -9000), ShowInTaskbar = false };
        var status = Get<ToolStripStatusLabel>(form, "_status");
        var list = Get<ListBox>(form, "_list");
        var problems = Get<ListBox>(form, "_problems");
        Document Active() => Get<Document>(form, "_active");
        bool Installed() => Get<ToolStripStatusLabel>(form, "_installed").Text!.Length > 0;
        form.Show();

        Check("opens with the starter menu and finds the game", () =>
        {
            Wait(() => list.Items.Count > 0, "the script list");
            Equal("starter.ivs", Active().Title);
            Equal(0, problems.Items.Count, "problems");
            Picture(form, "start");
        });

        // From here on only the copy is used.
        Check("uses the copy", () =>
        {
            ((Task)Call(form, "OpenGame", fake)!).ContinueWith(_ => { });
            Wait(() => Get<Installer>(form, "_installer").ArchivePath == archive && status.Text!.Contains("scripts in"), "the copy");
        });
        if (Get<Installer>(form, "_installer").ArchivePath != archive) { Failures.Add("stopped: the window still points at the real game"); return; }

        Check("shows mistakes while typing", () =>
        {
            var e = Active().Code;
            e.Show(e.LineCount - 1, 0, 0);
            Type(e, "\nvoid Broken()\n{\nDRAW_RECT(0.5, 0.5, 1);\nint cout = cuont;\n}");
            Wait(() => problems.Items.Count > 0, "problems");
            Picture(form, "errors");
            Equal(true, e.Caret.Line < Get<VScrollBar>(e, "_vertical").Value + (int)e.GetType().GetProperty("VisibleLines", Any)!.GetValue(e)!, "cursor in view");
            Equal(true, problems.Items[0]!.ToString()!.Contains("DRAW_RECT takes 8 values"), problems.Items[0]!.ToString()!);
            Call(form, "Install"); Application.DoEvents();
            Equal("Fix the errors first.", status.Text);
            while (e.IsModified) e.Undo();
            Wait(() => problems.Items.Count == 0, "no problems");
        });
        Check("shows what a native expects", () =>
        {
            var e = Active().Code;
            e.FindNext("DRAW_RECT(");
            Equal(true, status.Text!.Contains(" DRAW_RECT(float, float"), status.Text);
        });
        Check("notices an install by an older version", () =>
        {
            var installer = Get<Installer>(form, "_installer");
            File.Copy(archive, installer.BackupPath);
            var old = Core.Compiler.ScriptCompiler.Compile("old", "void main(){ WAIT(0); }").Script!;
            ImgArchive.Replace(archive, Installer.Slot, old.ToEncryptedBytes(Get<byte[]>(form, "_key")), Get<byte[]>(form, "_key"));
            Call(form, "UpdateInstalled");
            Equal(true, Get<ToolStripStatusLabel>(form, "_installed").Text!.Contains("again"));
            Call(form, "Install"); Wait(() => status.Text!.Contains("is installed") && !Get<bool>(form, "_busy"), "installing again");
            Equal("Script installed in GTA IV", Get<ToolStripStatusLabel>(form, "_installed").Text);
            Call(form, "Remove"); Wait(() => !Installed(), "removing");
        });
        Check("installs and removes", () =>
        {
            var cancelled = Answer(1, "dialog");
            Call(form, "Install"); Wait(() => cancelled() is not null, "the question"); Application.DoEvents();
            Equal(false, Installed(), "installed after Cancel");
            Equal(true, File.ReadAllBytes(archive).AsSpan().SequenceEqual(before), "unchanged after Cancel");

            var agreed = Answer(0);
            Call(form, "Install"); Wait(Installed, "installing");
            Equal(false, File.ReadAllBytes(archive).AsSpan().SequenceEqual(before), "unchanged after installing");
            Picture(form, "installed");
            Call(form, "Install"); Wait(() => status.Text!.Contains("is installed") && !Get<bool>(form, "_busy"), "installing again");

            Call(form, "Remove"); Wait(() => !Installed(), "removing");
            Equal(true, File.ReadAllBytes(archive).AsSpan().SequenceEqual(before), "restored");
            Equal(1, Directory.GetFiles(cd).Length, "files left behind");
        });
        Check("installs a ready-made script", () =>
        {
            // Kept in a folder of its own, and numbered the old way, as scripts from elsewhere are.
            string ready = Path.Combine(Directory.CreateTempSubdirectory("scostudio").FullName, "readymade.sco");
            var made = Core.Compiler.ScriptCompiler.Compile("readymade", "void main(){ while(true){ WAIT(0); } }", Core.Compiler.NativeHashes.Legacy).Script!;
            File.WriteAllBytes(ready, made.ToPlainBytes());
            ((Task)Call(form, "OpenFile", ready)!).ContinueWith(_ => { });
            Wait(() => Active().Title == "readymade.sco", "the script");
            Equal(true, Get<Button>(form, "_installButton").Visible, "Install shown");
            Answer(0);
            Call(form, "Install"); Wait(Installed, "installing");
            var now = ImgArchive.Open(archive, Get<byte[]>(form, "_key"));
            var slot = ScoFile.Load("x", now.Read(now.Entries.First(e => e.Name.Equals(Installer.Slot, StringComparison.OrdinalIgnoreCase))), Get<byte[]>(form, "_key"));
            Equal(true, slot.Code.AsSpan().SequenceEqual(Core.Compiler.ScriptCompiler.Compile("readymade", "void main(){ while(true){ WAIT(0); } }").Script!.Code), "numbered for this game");
            Call(form, "Remove"); Wait(() => !Installed(), "removing");
            Call(form, "CloseDocument", Active());
            Wait(() => Active().Title != "readymade.sco", "closing");
        });
        Check("a script opened from a file brings the extra scripts next to it", () =>
        {
            string home = Directory.CreateTempSubdirectory("scostudio").FullName;
            string ready = Path.Combine(home, "readymade.sco");
            Directory.CreateDirectory(Path.Combine(home, "extra scripts"));
            var made = Core.Compiler.ScriptCompiler.Compile("readymade", "void main(){ while(true){ WAIT(0); } }", Core.Compiler.NativeHashes.Legacy).Script!;
            var extra = Core.Compiler.ScriptCompiler.Compile("zz_extra_one", "void main(){ while(true){ WAIT(0); } }", Core.Compiler.NativeHashes.Legacy).Script!;
            File.WriteAllBytes(ready, made.ToPlainBytes());
            File.WriteAllBytes(Path.Combine(home, "extra scripts", "zz_extra_one.sco"), extra.ToPlainBytes());
            ((Task)Call(form, "OpenFile", ready)!).ContinueWith(_ => { });
            Wait(() => Active().Title == "readymade.sco", "the script");
            Answer(0);
            Call(form, "Install"); Wait(Installed, "installing");
            var now = ImgArchive.Open(archive, Get<byte[]>(form, "_key"));
            Equal(true, now.Entries.Any(e => e.Name.Equals("zz_extra_one.sco", StringComparison.OrdinalIgnoreCase)), "the extra script is in the archive");
            Call(form, "Remove"); Wait(() => !Installed(), "removing");
            Call(form, "CloseDocument", Active());
            Wait(() => Active().Title != "readymade.sco", "closing");
        });
        Check("shows game scripts in one reused tab", () =>
        {
            list.SelectedItem = "webringtonespurchase.sco"; Wait(() => Active().Title == "webringtonespurchase.sco", "the script");
            list.SelectedItem = "spcellphonemain.sco"; Wait(() => Active().Title == "spcellphonemain.sco" && status.Text!.Contains("functions"), "the next script");
            Equal(2, Get<List<Document>>(form, "_documents").Count);
            Picture(form, "game");
            string function = Active().Functions[^2];
            Active().GoToFunction(function);
            Equal(true, Active().View.LineText(Active().View.Caret.Line).Contains(function), "function in code");
            Call(form, "SwitchView");
            Active().GoToFunction(function);
            Equal(function + ":", Active().View.LineText(Active().View.Caret.Line));
            Picture(form, "assembly");
            Call(form, "SwitchView");
        });
        Check("searches inside scripts", () =>
        {
            Get<TextBox>(form, "_contains").Text = "DRAW_RECT";
            Call(form, "SearchAll"); Wait(() => status.Text!.Contains("scripts contain"), "the search", 120);
            Equal(true, list.Items.Count is > 5 and < 50, $"{list.Items.Count} scripts");
            list.SelectedIndex = 0; Wait(() => Active().Title == (string)list.Items[0]! && Active().Code.HasSelection, "the match");
            Equal("DRAW_RECT", Active().Code.SelectedText);
        });
        Check("language guide", () => { Call(form, "ShowGuide"); Equal("Language guide", Active().Title); Picture(form, "guide"); });
        Check("remembers the last script", () =>
        {
            string mine = Path.Combine(fake, "mine.ivs");
            File.WriteAllText(mine, "void main(){ WAIT(0); }");
            ((Task)Call(form, "OpenFile", mine)!).ContinueWith(_ => { }); Wait(() => Active().Title == "mine.ivs", "the script");
            Equal(mine, Call(form, "LastScript"));
            File.Delete(mine); Equal<object?>(null, Call(form, "LastScript"), "a script that is gone");
        });
        Check("asks before closing changed work", () =>
        {
            Call(form, "Activate", Get<List<Document>>(form, "_documents")[0]);
            Type(Active().Code, "/");
            var asked = Answer(2);
            form.Close(); Wait(() => asked() is not null, "the question"); Application.DoEvents();
            Equal(true, form.Visible, "still open after Cancel");
            var dropped = Answer(1);
            form.Close(); Wait(() => !form.Visible, "closing");
        });
        Directory.Delete(fake, recursive: true);
    }
}
