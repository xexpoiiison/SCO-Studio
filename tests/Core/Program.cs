using System.Globalization;
using ScoStudio.Core;
using ScoStudio.Core.Compiler;

// Plain checks, so running the tests needs nothing but the .NET SDK: dotnet run --project tests/Core
int passed = 0;
var failures = new List<string>();

void Check(string name, Action test)
{
    try { test(); passed++; }
    catch (Exception e) { failures.Add($"{name}: {e.Message}"); }
}

static void Equal<T>(T expected, T actual, string what = "result")
{
    if (!EqualityComparer<T>.Default.Equals(expected, actual)) throw new Exception($"{what}: expected [{expected}], got [{actual}]");
}

static ScoFile Compile(string source, NativeHashes hashes = NativeHashes.Current)
{
    var r = ScriptCompiler.Compile("test", source, hashes);
    if (!r.Succeeded) throw new Exception(string.Join("; ", r.Diagnostics));
    if (hashes == NativeHashes.Legacy) return r.Script!;
    // The decompiler must agree with everything the compiler writes.
    var back = Decompiler.Run(r.Script!);
    if (back.Problems.Count > 0) throw new Exception("decompiler: " + string.Join("; ", back.Problems));
    foreach (var f in back.Functions) if (FlowCheck.Run(f) == FlowCheck.Outcome.Mismatch) throw new Exception($"run order differs in {f.Name}");
    return r.Script!;
}

static string Output(string source)
{
    var text = new List<string>();
    var vm = new Simulator(Compile(source), (vm, name, a, r) =>
    {
        switch (name)
        {
            case "PRINTSTRING": text.Add(vm.Text(a[0])); break;
            case "PRINTINT": text.Add(a[0].ToString(CultureInfo.InvariantCulture)); break;
            case "PRINTFLOAT": text.Add(Simulator.AsFloat(a[0]).ToString("0.###", CultureInfo.InvariantCulture)); break;
            case "PRINTVECTOR": text.Add(string.Join("/", a.Select(x => Simulator.AsFloat(x).ToString("0.###", CultureInfo.InvariantCulture)))); break;
            case "GET_GAME_TIMER": vm.Write(a[0], 1234); break;
            case "IS_PAUSE_MENU_ACTIVE": r[0] = 1; text.Add("asked"); break;
            default: throw new Exception("unexpected native " + name);
        }
    });
    while (vm.RunFrame()) { }
    return string.Join(" ", text);
}

void Runs(string name, string expected, string body, string before = "") =>
    Check(name, () => Equal(expected, Output($"{before}\nvoid main()\n{{\n{body}\n}}")));

// ---- The language ---------------------------------------------------------------------------------------------------

Runs("integers", "7 -3 12 3 1 14", "PRINTINT(3+4); PRINTINT(2-5); PRINTINT(3*4); int a=10; PRINTINT(a/3); PRINTINT(a%3); PRINTINT(2+3*4);");
Runs("integer sizes", "-16 -17 -32768 -32769 159 160 32767 32768 40000 65535 65536 -100000 2147483647 -2147483648",
    "PRINTINT(-16); PRINTINT(-17); PRINTINT(-32768); PRINTINT(-32769); PRINTINT(159); PRINTINT(160); PRINTINT(32767); PRINTINT(32768); PRINTINT(40000); PRINTINT(65535); PRINTINT(65536); PRINTINT(-100000); PRINTINT(0x7FFFFFFF); PRINTINT(-2147483648);");
Runs("floats", "1.5 2 0.5 7.5 -2.5 3", "PRINTFLOAT(1.5); float x=2; PRINTFLOAT(x); PRINTFLOAT(1/x); int i=5; PRINTFLOAT(i*1.5); PRINTFLOAT(-2.5); PRINTINT((int)3.9);");
Runs("order of operations", "6 -1 1 0", "int a=8; int b=2; PRINTINT(a-b*1); PRINTINT(1-a/(b+2)); PRINTINT(a>b && b<3); PRINTINT(!(a>b) || b==3);");
Runs("left to right", "3 4", "int a=10; PRINTINT(a-5-2); PRINTINT(a*2/5);");
Runs("compound assignment", "6 3 15 5 6 5", "int a=5; a++; PRINTINT(a); a-=3; PRINTINT(a); a*=5; PRINTINT(a); a/=3; PRINTINT(a); ++a; PRINTINT(a); a--; PRINTINT(a);");
Runs("while and break", "0 1 2", "int i=0; while(true){ if(i==3) break; PRINTINT(i); i++; }");
Runs("for and continue", "0 2 4", "for(int i=0;i<5;i++){ if(i%2==1) continue; PRINTINT(i); }");
Runs("do while", "0 1 2", "int i=0; do { PRINTINT(i); i++; } while(i<3);");
Runs("do while with continue", "0 2", "int i=-1; do { i++; if(i==1) continue; PRINTINT(i); } while(i<2);");
Runs("nested loops", "0 1 10 11", "for(int a=0;a<2;a++) for(int b=0;b<2;b++) PRINTINT(a*10+b);");
Runs("else if", "b", "int x=2; if(x==1) PRINTSTRING(\"a\"); else if(x==2) PRINTSTRING(\"b\"); else PRINTSTRING(\"c\");");
Runs("switch", "two other three fall", "for(int i=2;i<5;i++) switch(i){ case 2: PRINTSTRING(\"two\"); break; case 4: PRINTSTRING(\"three\"); case 9: PRINTSTRING(\"fall\"); break; default: PRINTSTRING(\"other\"); }");
Runs("break inside switch inside loop", "0 1 2 done", "int i=0; while(i<3){ switch(i){ case 1: PRINTINT(1); break; default: PRINTINT(i); break; } i++; } PRINTSTRING(\"done\");");
Runs("continue inside switch", "0 2", "for(int i=0;i<3;i++){ switch(i){ case 1: continue; } PRINTINT(i); }");
Runs("and/or skip the right side", "asked 1 0 1", "int a=0; PRINTINT(a==0 && IS_PAUSE_MENU_ACTIVE()); PRINTINT(a==1 && IS_PAUSE_MENU_ACTIVE()); PRINTINT(a==0 || IS_PAUSE_MENU_ACTIVE());");
Runs("and/or give 0 or 1", "1 1 1", "int a=4; int b=2; PRINTINT(a&&b); PRINTINT(a||b); PRINTINT((a&&b)||(b&&0));");
Runs("mixed and/or", "1 0", "int a=1; int b=0; int c=1; PRINTINT(a && (b || c) && !b); PRINTINT((a && b) || (b && c));");
Runs("bitwise", "4 7 3", "int a=6; PRINTINT(a&5); PRINTINT(a|1); PRINTINT(a^5);");
Runs("functions", "8 120", "PRINTINT(Add(3,5)); PRINTINT(Factorial(5));", "int Add(int a,int b){return a+b;} int Factorial(int n){ if(n<2) return 1; return n*Factorial(n-1); }");
Runs("many locals", "55", "int a=1;int b=2;int c=3;int d=4;int e=5;int f=6;int g=7;int h=8;int i=9;int j=10; PRINTINT(a+b+c+d+e+f+g+h+i+j);");
Runs("pointers", "9 1234", "int x=4; Change(&x); PRINTINT(x); int t; GET_GAME_TIMER(&t); PRINTINT(t);", "void Change(int* p){ *p = *p + 5; }");
Runs("vectors", "1/2/3 2/4/6 5 0.5/1/1.5 3/3/4",
    "vec3 a=vec3(1,2,3); PRINTVECTOR(a); vec3 b=a+a; PRINTVECTOR(b); b.x=5; PRINTFLOAT(b.x); PRINTVECTOR(a/2); PRINTVECTOR(Shift(a));", "vec3 Shift(vec3 v){ v.x += 2; v = v + vec3(0,1,1); return v; }");
Runs("statics", "5 2.5 1 hi 0", "PRINTINT(a); PRINTFLOAT(b); PRINTINT(c); PRINTSTRING(d); PRINTINT(e);", "int a=5; float b=2.5; bool c=true; char d[16]=\"hi\"; int e;");
Runs("static that must be set at the start", "text 7", "PRINTSTRING(a); PRINTINT(b);", "char* a=\"text\"; int b=Seven(); int Seven(){return 7;}");
Runs("arrays", "3 1 20 3 6", "PRINTINT(a.length); PRINTINT(a[0]); a[1]=20; PRINTINT(a[1]); PRINTINT(a[2]); int t=0; for(int i=0;i<3;i++) t+=l[i]; PRINTINT(t);".Replace("int t=0;", "int l[3]={1,2,3}; int t=0;"), "int a[3]={1,2,3};");
Runs("array of vectors", "4/5/6 5 9", "PRINTVECTOR(v[1]); PRINTFLOAT(v[1].y); v[0].z=9; PRINTFLOAT(v[0].z);", "vec3 v[2]={vec3(1,2,3),vec3(4,5,6)};");
Runs("array of text", "b", "PRINTSTRING(names[1]);", "char* names[]={\"a\",\"b\"};");
Runs("local array starts at zero", "0 0 8", "int a[8]; PRINTINT(a[0]); PRINTINT(a[7]); PRINTINT(a.length);");
Runs("locals start at zero", "0 0 0/0/0", "int a; float b; vec3 c; PRINTINT(a); PRINTFLOAT(b); PRINTVECTOR(c);");
Runs("text labels", "Page 3 of 10", "char t[32]=\"Page \"; int n=3; t+=n; t+=\" of \"; t+=10; PRINTSTRING(t);");
Runs("label from number", "42", "char t[16]; t=42; PRINTSTRING(t);");
Runs("label passed to a function", "hello", "char t[16]=\"hello\"; Say(t);", "void Say(char* s){PRINTSTRING(s);}");
Runs("constants", "30 1.5", "PRINTINT(TOTAL); PRINTFLOAT(HALF*3);", "const int A=10; const int TOTAL=A*3; const float HALF=0.5;");
Runs("hash", "418536135", "PRINTINT(HASH(\"INFERNUS\"));");
Runs("text escapes", "a\"b\\c", "PRINTSTRING(\"a\\\"b\\\\c\");");
Runs("scopes", "2 1", "int a=1; { int a2=2; PRINTINT(a2); } PRINTINT(a);");
Runs("globals", "12", "GLOBAL[500]=12; PRINTINT(GLOBAL[500]);");
Runs("comments", "1", "/* a \n b */ PRINTINT(1); // end");
Check("text as long as allowed", () => Equal(new string('x', 254), Output($"void main(){{ PRINTSTRING(\"{new string('x', 254)}\"); }}")));
Check("older game versions use other hashes", () =>
{
    var hash = Instruction.DecodeAll(Compile("void main(){ WAIT(0); }", NativeHashes.Legacy).Code).First(i => i.Op == Op.Native).Hash;
    Equal(Signatures.HashName("WAIT"), hash);
    Equal("WAIT", Natives.Name(hash));
});

// ---- Mistakes -------------------------------------------------------------------------------------------------------

void Fails(string source, string message, int line = 0) => Check($"error: {message}", () =>
{
    var r = ScriptCompiler.Compile("test", source);
    if (r.Succeeded) throw new Exception("it compiled");
    if (!r.Diagnostics.Any(d => d.IsError && d.Message.Contains(message) && (line == 0 || d.At.Line == line))) throw new Exception("got: " + string.Join("; ", r.Diagnostics));
});

Fails("void main(){ PRINTINT(1) }", "Expected ';'", 1);
Fails("int a;", "needs a function called main");
Fails("void main()\n{\n DRAW_RECT(0.5,0.5,1,1,0,0,0);\n}", "DRAW_RECT takes 8 values, but got 7", 3);
Fails("void main(){ SET_TEXT_FONT(1.5); }", "whole number");
Fails("void main(){ PRINTSTRING(5); }", "needs text");
Fails("void main(){ int a; GET_GAME_TIMER(a); }", "written with &");
Fails("void main(){ DRAW_RCT(1); }", "Did you mean DRAW_RECT?");
Fails("void main(){ int count; cuont = 1; }", "Did you mean count?");
Fails("void main(){ int a = 1.5; }", "Convert it with (int)");
Fails("void main(){ float f=1; if(f) {} }", "Compare it");
Fails("int F(){ int a=1; if(a) return 1; } void main(){ F(); }", "without returning a value");
Fails("void main(){ break; }", "break only works");
Fails("void main(){ int a; int a; }", "already exists");
Fails("const int A=1; void main(){ A=2; }", "cannot be changed");
Fails("void main(){ switch(1){ case 1: break; case 1: break; } }", "two cases for 1");
Fails("int a[3]; void main(){ a[3]=1; }", "items 0 to 2");
Fails("char t[16]=\"this text is much too long\"; void main(){}", "the label holds 15");
Fails("void main(){ int a=5/0; }", "divides by zero");
Fails("void main(){ char* a=\"x\"; if(a==\"x\"){} }", "COMPARE_STRING");
Fails("void main(){ PRINTSTRING(\"oops); }", "never closed");
Fails("void main(){ ", "never closed");
Fails("void main(){ int x = WAIT(0); }", "returns nothing");
Fails("void F(int a){} void main(){ F(); }", "takes 1 value, but got 0");
Fails("void WAIT(int a){} void main(){}", "built-in function");
Fails("void main(){ a b c; }", "Expected");
Fails("void main(){ int bad1 = x1; int bad2 = x2; }", "'x2'"); // keeps going after the first mistake

void Warns(string source, bool expected) => Check($"freeze warning {(expected ? "given" : "not given")}: {source}", () =>
    Equal(expected, ScriptCompiler.Compile("test", source).Diagnostics.Any(d => !d.IsError && d.Message.Contains("freeze"))));
Warns("void main(){ while(true){ } }", true);
Warns("void main(){ while(!HAS_MODEL_LOADED(5)) { } }", true);
Warns("void main(){ while(true){ WAIT(0); } }", false);
Warns("void Pause(){ WAIT(0); } void main(){ while(true) Pause(); }", false);
Warns("void main(){ int i; while(i<3) i++; }", false);
Warns("void main(){ for(;;) { } }", true);

// ---- The starter menu -------------------------------------------------------------------------------------------------------

string root = AppContext.BaseDirectory;
while (!Directory.Exists(Path.Combine(root, "templates"))) root = Path.GetDirectoryName(root) ?? throw new Exception("templates folder not found");

Check("starter menu", () =>
{
    var menu = Compile(File.ReadAllText(Path.Combine(root, "templates", "starter.ivs")));
    var calls = new List<string>();
    var text = new List<string>();
    int key = 0, loads = 0, clock = 5000;
    bool playing = true;
    var vm = new Simulator(menu, (vm, name, a, r) =>
    {
        calls.Add(name);
        switch (name)
        {
            case "GET_PLAYER_ID" or "CONVERT_INT_TO_PLAYERINDEX": r[0] = 0; break;
            case "IS_PLAYER_PLAYING": r[0] = playing ? 1 : 0; break;
            case "IS_GAME_KEYBOARD_KEY_JUST_PRESSED": r[0] = a[0] == key ? 1 : 0; break;
            case "IS_PAUSE_MENU_ACTIVE": r[0] = 0; break;
            case "IS_SCREEN_FADED_IN": r[0] = 1; break;
            case "GET_GAME_TIMER": vm.Write(a[0], clock += 100); break;
            case "GET_PLAYER_CHAR": vm.Write(a[1], 77); break;
            case "IS_CHAR_IN_ANY_CAR": Equal(77, a[0]); r[0] = 1; break;
            case "GET_CAR_CHAR_IS_USING": Equal(77, a[0]); vm.Write(a[1], 55); break;
            case "FIX_CAR": Equal(55, a[0]); break;
            case "SET_CHAR_HEALTH": Equal(77, a[0]); Equal(200, a[1]); break;
            case "ADD_ARMOUR_TO_CHAR": Equal(77, a[0]); Equal(100, a[1]); break;
            case "HAS_MODEL_LOADED": r[0] = ++loads >= 3 ? 1 : 0; break;
            case "REQUEST_MODEL" or "MARK_MODEL_AS_NO_LONGER_NEEDED": Equal((int)Signatures.HashName("infernus"), a[0]); break;
            case "GET_OFFSET_FROM_CHAR_IN_WORLD_COORDS": for (int i = 0; i < 3; i++) vm.Write(a[4 + i], Simulator.Bits(10 + i)); break;
            case "CREATE_CAR":
                Equal("10 11 12", string.Join(" ", a[1..4].Select(x => Simulator.AsFloat(x).ToString(CultureInfo.InvariantCulture))), "car position");
                Equal(1, a[5]);
                vm.Write(a[4], 99);
                break;
            case "MARK_CAR_AS_NO_LONGER_NEEDED": Equal(99, vm.Read(a[0])); break;
            case "DISPLAY_TEXT_WITH_LITERAL_STRING": Equal("STRING", vm.Text(a[2])); text.Add(vm.Text(a[3])); break;
            case "DRAW_RECT":
                foreach (int x in a[..4]) if (Simulator.AsFloat(x) is < 0 or > 1) throw new Exception("drawn off the screen");
                foreach (int x in a[4..]) if (x is < 0 or > 255) throw new Exception("bad colour");
                break;
            case "CLEAR_WANTED_LEVEL" or "SET_TEXT_FONT" or "SET_TEXT_SCALE" or "SET_TEXT_COLOUR" or "SET_TEXT_DROPSHADOW" or "SET_TEXT_PROPORTIONAL": break;
            default: throw new Exception("unexpected native " + name);
        }
    });
    void Press(int k) { calls.Clear(); text.Clear(); key = k; if (!vm.RunFrame()) throw new Exception("the menu ended"); key = 0; }
    const int Open = 65, Up = 72, Down = 80, Select = 76;

    Press(0); Press(0);
    Equal(false, calls.Contains("DRAW_RECT"), "drawn while closed");
    Equal("Script Menu ready: press F7", string.Join("|", text), "notice");
    for (int i = 0; i < 100; i++) Press(0);
    Equal(0, text.Count, "notice after ten seconds");
    Press(Select);
    Equal(false, calls.Contains("SET_CHAR_HEALTH"), "acted while closed");
    Press(Open);
    Equal("Script Menu|Full health and armour|Lose wanted level|Never wanted|Repair vehicle|Spawn Infernus|OFF", string.Join("|", text), "menu text");
    Press(Select); Equal(true, calls.Contains("SET_CHAR_HEALTH") && calls.Contains("ADD_ARMOUR_TO_CHAR"), "health");
    Press(Down); Press(Select); Equal(1, calls.Count(c => c == "CLEAR_WANTED_LEVEL"), "wanted");
    Press(Down); Press(Select); Equal("ON", text[^1], "toggle");
    Press(0); Equal(1, calls.Count(c => c == "CLEAR_WANTED_LEVEL"), "never wanted keeps working");
    Press(Open); Press(0); Equal(true, calls.Contains("CLEAR_WANTED_LEVEL") && !calls.Contains("DRAW_RECT"), "never wanted while closed");
    Press(Open); Press(Select); Equal("OFF", text[^1], "toggle off");
    Press(Down); Press(Select); Equal(true, calls.Contains("FIX_CAR"), "repair");
    Press(Down); Press(Select); Press(0); Press(0); Equal(3, loads, "waits for the model");
    Press(Down); Press(Select); Equal(true, calls.Contains("SET_CHAR_HEALTH"), "wraps to the top");
    Press(Up); Press(Up); Press(Select); Equal(true, calls.Contains("FIX_CAR"), "wraps to the bottom");
    playing = false; Press(Select); Press(0); Equal(false, calls.Contains("DRAW_RECT"), "hidden while dead");
    playing = true;
    for (int i = 0; i < 5000; i++) Press(i % 7 == 0 ? Down : 0);
    Console.WriteLine($"Menu: {menu.Code.Length} bytes of code, deepest stack {vm.DeepestStack} of 1024 words");
});

Check("every template compiles without warnings", () =>
{
    foreach (string file in Directory.GetFiles(Path.Combine(root, "templates"), "*.ivs"))
    {
        var r = ScriptCompiler.Compile("t", File.ReadAllText(file));
        if (r.Diagnostics.Count > 0) throw new Exception($"{Path.GetFileName(file)}: {string.Join("; ", r.Diagnostics)}");
    }
});

// ---- Starting the script from main ----------------------------------------------------------------------------------

Check("main keeps the script running", () =>
{
    var main = Compile("""
        int before; int inLoop;
        void Other() { before++; }
        void Update() { PRINTINT(inLoop); inLoop++; }
        void main()
        {
            before = 7;
            PRINTSTRING("--------------------------------------------");
            PRINTSTRING("CHOOSING PLAY MODE: ");
            PRINTSTRING("RELEASE MODE");
            PRINTNL();
            PRINTSTRING("--------------------------------------------");
            THIS_SCRIPT_SHOULD_BE_SAVED();
            int tries = 0;
            while (tries < 3) { if (tries == 1) Other(); tries++; }
            if (tries == 0) WAIT(0);
            FORCE_LOADING_SCREEN(0);
            while (true) { WAIT(0); int now; GET_GAME_TIMER(&now); Update(); PRINTINT(before); }
        }
        """);
    var patched = Launcher.Patch(main, "ambdebug", NativeHashes.Current);
    Equal(main.Code.Length, patched.Code.Length, "size");
    Equal(0, Decompiler.Run(patched).Problems.Count, "problems");
    int running = 0, frame = 0; bool requested = false, loaded = false;
    var log = new List<string>();
    var vm = new Simulator(patched, (vm, name, a, r) =>
    {
        if (name.Contains("SCRIPT") && a.Length > 0) Equal("ambdebug", vm.Text(a[0]));
        switch (name)
        {
            case "PRINTINT": log.Add(a[0].ToString()); break;
            case "GET_GAME_TIMER": vm.Write(a[0], 1); break;
            case "GET_NUMBER_OF_INSTANCES_OF_STREAMED_SCRIPT": r[0] = running; break;
            case "HAS_SCRIPT_LOADED": r[0] = loaded ? 1 : 0; break;
            case "REQUEST_SCRIPT": requested = true; log.Add("request"); break;
            case "START_NEW_SCRIPT": Equal(true, loaded); Equal(1024, a[1]); running++; r[0] = 5; log.Add("start"); break;
            case "MARK_SCRIPT_AS_NO_LONGER_NEEDED": loaded = requested = false; log.Add("mark"); break;
            case "THIS_SCRIPT_SHOULD_BE_SAVED" or "FORCE_LOADING_SCREEN": break;
            default: throw new Exception("unexpected native " + name);
        }
    });
    void Frame() { if (!vm.RunFrame()) throw new Exception("main ended"); if (requested && ++frame % 3 == 0) loaded = true; }
    Frame(); // up to the first WAIT
    for (int i = 0; i < 6; i++) Frame();
    Equal("0 request 8 1 request 8 2 request 8 3 start mark 8 4 8 5 8", string.Join(" ", log), "new game");
    log.Clear(); running = 0; // as after loading a save
    for (int i = 0; i < 4; i++) Frame();
    Equal(1, log.Count(x => x == "start"), "started again");
    int depth = vm.DeepestStack;
    for (int i = 0; i < 2000; i++) Frame();
    Equal(depth, vm.DeepestStack, "stack use");
    Equal(1, running);
});

// ---- Installing. Needs the game, so it only runs when its folder is given. Works on a copy. ---------------------------

if (args is [var game, ..])
{
    var key = GameKey.FromExe(Path.Combine(game, "GTAIV.exe"));
    string original = Path.Combine(game, "common", "data", "cdimages", "script.img");
    if (File.Exists(original + ".scostudio-backup")) original += ".scostudio-backup"; // a script is installed
    string folder = Directory.CreateTempSubdirectory("scostudio-test").FullName, copy = Path.Combine(folder, "script.img");
    File.Copy(original, copy);
    byte[] before = File.ReadAllBytes(original);
    byte[] Slot() { var a = ImgArchive.Open(copy, key); return a.Read(a.Entries.First(e => e.Name.Equals(Installer.Slot, StringComparison.OrdinalIgnoreCase))); }
    byte[] MainScript() { var a = ImgArchive.Open(copy, key); return a.Read(a.Entries.First(e => e.Name.Equals(Installer.Main, StringComparison.OrdinalIgnoreCase))); }
    void Same() { if (!File.ReadAllBytes(copy).AsSpan().SequenceEqual(before)) throw new Exception("the archive differs from the original"); }

    Check("encrypting gives back the game's own bytes", () =>
    {
        var archive = ImgArchive.Open(original, key);
        foreach (var e in archive.Entries)
        {
            var bytes = archive.Read(e);
            if (!ScoFile.Load(e.Name, bytes, key).ToEncryptedBytes(key).AsSpan().SequenceEqual(bytes)) throw new Exception(e.Name);
        }
    });
    Check("replacing an entry with itself changes nothing", () => { ImgArchive.Replace(copy, Installer.Slot, Slot(), key); Same(); });
    byte[] MainBefore() { var a = ImgArchive.Open(original, key); return a.Read(a.Entries.First(e => e.Name == "main.sco")); }
    Check("the game's main script keeps its layout", () =>
    {
        var main = ScoFile.Load("main", MainBefore(), key);
        var patched = Launcher.Patch(main, "ambdebug", NativeHashes.Current);
        Equal(main.Code.Length, patched.Code.Length);
        var changed = Enumerable.Range(0, main.Code.Length).Where(i => main.Code[i] != patched.Code[i]).ToList();
        int blockEnd = changed.Last(i => i < 0x1000);
        Equal(true, changed.Count(i => i > blockEnd) <= 4, "bytes changed outside the messages");
        var result = Decompiler.Run(patched);
        Equal(0, result.Problems.Count, "problems");
        foreach (var f in result.Functions) if (FlowCheck.Run(f) == FlowCheck.Outcome.Mismatch) throw new Exception(f.Name);
// The changed call is the first one in the endless loop, and the new function calls what was there before.
        string before = Decompiler.Run(main).Text, after = result.Text;
        var old = System.Text.RegularExpressions.Regex.Match(before, @"while \((?:!!)?(?:1|true)\)\s*\{\s*WAIT\(0\);\s*GET_GAME_TIMER\(&s_\d+\);\s*(sub_\w+)\(\);");
        var now = System.Text.RegularExpressions.Regex.Match(after, @"while \((?:!!)?(?:1|true)\)\s*\{\s*WAIT\(0\);\s*GET_GAME_TIMER\(&s_\d+\);\s*(sub_\w+)\(\);");
        Equal(true, old.Success && now.Success, "loop found");
        Equal(true, System.Text.RegularExpressions.Regex.IsMatch(after, $@"void {now.Groups[1].Value}\(\)\s*\{{\s*{old.Groups[1].Value}\(\);\s*if \(!GET_NUMBER_OF_INSTANCES_OF_STREAMED_SCRIPT"), "new function");
        Console.WriteLine($"Main: the loop calls {now.Groups[1].Value}, which calls {old.Groups[1].Value} and then keeps the script running");
    });
    Check("install, update, uninstall", () =>
    {
        var installer = Installer.ForArchive(copy, key);
        Equal(false, installer.IsInstalled);
        Equal(NativeHashes.Current, installer.Hashes);
        var menu = Compile(File.ReadAllText(Path.Combine(root, "templates", "starter.ivs")));
        installer.Install(menu);
        Equal(true, installer.IsInstalled);
        Equal(NativeHashes.Current, installer.Hashes);
        Equal(true, ScoFile.Load("x", Slot(), key).Code.AsSpan().SequenceEqual(menu.Code), "installed code");
        long size = new FileInfo(copy).Length;
        var big = Compile($"int a[2000]; void main(){{ {string.Concat(Enumerable.Repeat("PRINTINT(a[5]);", 4000))} }}");
        Equal(4080, Launcher.StackFor(big), "stack for 2001 statics");
        Equal(1024, Launcher.StackFor(menu), "stack for the starter menu");
        installer.Install(big); installer.Install(big);
        Equal(true, Instruction.DecodeAll(ScoFile.Load("x", MainScript(), key).Code).Any(i => i.Op == Op.PushS16 && i.A == 4080), "main starts it with a stack of 4080");
        long bigSize = new FileInfo(copy).Length;
        installer.Install(big);
        Equal(bigSize, new FileInfo(copy).Length, "size after installing again");
        Equal(true, ScoFile.Load("x", Slot(), key).Code.AsSpan().SequenceEqual(big.Code), "large script");
        installer.Uninstall();
        Equal(false, installer.IsInstalled);
        Same();
        Equal(1, Directory.GetFiles(folder).Length, "files left behind");
        var tooBig = Compile("int a[9000]; void main(){ PRINTINT(a[5]); }");
        bool refused = false;
        try { installer.Install(tooBig); } catch (InvalidDataException) { refused = true; }
        Equal(true, refused, "a script whose statics fill every stack is refused");
        Equal(false, installer.IsInstalled);
        Same();
    });
    if (args.Length > 1) Check("a ready-made script from a file", () => // the packed file a console compiler writes
    {
        var installer = Installer.ForArchive(copy, key);
        var script = ScoFile.Load(args[1], File.ReadAllBytes(args[1]), key).For(installer.Hashes);
        installer.Install(script);
        var back = ScoFile.Load("x", Slot(), key);
        Equal(true, back.Code.AsSpan().SequenceEqual(script.Code) && back.Statics.SequenceEqual(script.Statics), "installed as it was");
        if (args.Length > 2) Equal(true, File.ReadAllBytes(args[2]).AsSpan(24).SequenceEqual(script.ToPlainBytes().AsSpan(24)), "same as " + args[2]);
        installer.Uninstall();
        Same();
    });
    Check("extra scripts are added, replaced and taken out again", () =>
    {
        var installer = Installer.ForArchive(copy, key);
        var menu = Compile("void main(){ WAIT(0); }");
        ScoFile Named(string name, string source) { var c = Compile(source); return new ScoFile { Name = name, WasEncrypted = false, Code = c.Code, Statics = c.Statics, Globals = c.Globals, Flags = c.Flags, Signature = c.Signature }; }
        var first = Named("extra_one", "void main(){ PRINTINT(1); WAIT(0); }");
        var second = Named("extra_two", "int a[300]; void main(){ PRINTINT(a[2]); WAIT(0); }");
        var clash = Named("main", "void main(){ WAIT(0); }");
        var twice = Named("EXTRA_ONE", "void main(){ WAIT(0); }");
        var result = installer.Install(menu, [first, second, clash, twice]);
        Equal(2, result.Added, "added");
        Equal(2, result.Skipped.Count, "left out");
        var archive = ImgArchive.Open(copy, key);
        Equal(true, archive.Entries.Any(e => e.Name == "extra_one.sco") && archive.Entries.Any(e => e.Name == "extra_two.sco"), "both are in the archive");
        Equal(true, ScoFile.Load("x", archive.Read(archive.Entries.First(e => e.Name == "extra_two.sco")), key).Code.AsSpan().SequenceEqual(second.Code), "extra script as compiled");
        Equal(true, ScoFile.Load("x", Slot(), key).Code.AsSpan().SequenceEqual(menu.Code), "menu installed");
        installer.Install(menu, [second]);
        archive = ImgArchive.Open(copy, key);
        Equal(false, archive.Entries.Any(e => e.Name == "extra_one.sco"), "a script no longer given is taken out");
        Equal(true, archive.Entries.Any(e => e.Name == "extra_two.sco"), "a script given again stays");
        Equal("extra_two.sco", string.Join(",", installer.Added), "list of added scripts");
        installer.Uninstall();
        Same();
        Equal(1, Directory.GetFiles(folder).Length, "files left behind");
    });
    Check("the limit plugin goes in and comes out, and leaves another dinput8.dll alone", () =>
    {
        Equal(true, LimitPlugin.CanInstall(folder), "can install into an empty folder");
        Equal(ScriptLimit.Original, ScriptLimit.InGame(folder), "limit without the plugin");
        LimitPlugin.Install(folder, ScriptLimit.Raised);
        Equal(true, LimitPlugin.IsInstalled(folder), "installed");
        Equal(ScriptLimit.Tested, ScriptLimit.InGame(folder), "limit with the plugin");
        LimitPlugin.Remove(folder);
        Equal(false, File.Exists(Path.Combine(folder, "dinput8.dll")), "plugin removed");
        Equal(ScriptLimit.Original, ScriptLimit.InGame(folder), "limit after removing it");
        File.WriteAllText(Path.Combine(folder, "dinput8.dll"), "another mod");
        Equal(false, LimitPlugin.CanInstall(folder), "another mod's dinput8.dll");
        bool refused = false; try { LimitPlugin.Install(folder, ScriptLimit.Raised); } catch (InvalidDataException) { refused = true; }
        Equal(true, refused, "install refused");
        LimitPlugin.Remove(folder);
        Equal("another mod", File.ReadAllText(Path.Combine(folder, "dinput8.dll")), "the other mod's file");
        File.Delete(Path.Combine(folder, "dinput8.dll"));
        Equal(1, Directory.GetFiles(folder).Length, "files left behind");
    });
    Check("uninstall keeps changes made by other tools", () =>
    {
        var installer = Installer.ForArchive(copy, key);
        installer.Install(Compile("void main(){ WAIT(0); }"));
        var other = ImgArchive.Open(copy, key).Entries.First(e => e.Name == "stunt.sco" || e.Name == "taxi.sco").Name;
        ImgArchive.Replace(copy, other, [1, 2, 3], key);
        installer.Uninstall();
        var archive = ImgArchive.Open(copy, key);
        Equal(3, archive.Entries.First(e => e.Name == other).Size, "the other change");
        Equal(true, ScoFile.Load("x", Slot(), key).Code.Length == 371, "original ambdebug is back");
        Equal(true, archive.Read(archive.Entries.First(e => e.Name == "main.sco")).AsSpan().SequenceEqual(MainBefore()), "original main is back");
    });
    Check("an episode installs into its own archive and comes back whole", () =>
    {
        string episode = Path.Combine(game, "TBoGT", "common", "data", "cdimages", "script.img");
        if (!File.Exists(episode)) { Console.WriteLine("  (no TBoGT in this game folder, skipped)"); return; }
        if (File.Exists(episode + ".scostudio-backup")) episode += ".scostudio-backup"; // use the game's own scripts, if a script is installed now
        string root = Path.Combine(folder, "ep");
        string dir = Path.Combine(root, "TBoGT", "common", "data", "cdimages");
        Directory.CreateDirectory(dir);
        File.Copy(episode, Path.Combine(dir, "script.img"));
        File.Copy(Path.Combine(game, "TBoGT", "common", "data", "images.txt"), Path.Combine(root, "TBoGT", "common", "data", "images.txt"));
        string netImg = Path.Combine(game, "TBoGT", "common", "data", "cdimages", "script_network.img");
        if (File.Exists(netImg)) File.Copy(netImg, Path.Combine(dir, "script_network.img"));
        byte[] before = File.ReadAllBytes(Path.Combine(dir, "script.img"));
        var installer = new Installer(root, key, "TBoGT");
        Equal(false, installer.IsInstalled, "installed before");
        installer.Install(Compile("void main(){ WAIT(0); }"));
        Equal(true, installer.IsInstalled, "installed after");
        Equal(false, File.ReadAllBytes(Path.Combine(dir, "script.img")).AsSpan().SequenceEqual(before), "archive changed");
        installer.Uninstall();
        Equal(true, File.ReadAllBytes(Path.Combine(dir, "script.img")).AsSpan().SequenceEqual(before), "archive back");
        Directory.Delete(root, recursive: true);
    });
    Directory.Delete(folder, recursive: true);
}
else Console.WriteLine("Installing was not tested. Add the GTAIV folder to the command to test it on a copy.");

foreach (string f in failures) Console.WriteLine("FAILED " + f);
Console.WriteLine($"{passed} passed, {failures.Count} failed");
return failures.Count == 0 ? 0 : 1;
