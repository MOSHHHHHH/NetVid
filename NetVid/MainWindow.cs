using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace NetVid;

internal sealed class MainWindow : Form
{
    private static readonly string Home = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NetVid");
    private static readonly string CurrentVersion = typeof(MainWindow).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion.Split('+')[0];
    private static readonly string DefaultFolder = Path.GetDirectoryName(Environment.ProcessPath)!;
    private static readonly string SettingsPath = Path.Combine(Home, "settings.json");
    private readonly HttpClient http = new() { Timeout = TimeSpan.FromMinutes(3) };
    private readonly CancellationTokenSource lifetime = new();
    private readonly EngineSetup setup;
    private readonly Jobs jobs;
    private readonly TextBox input = new() { Width = 475, AccessibleName = "קישור או מילות חיפוש" };
    private readonly Button action = ButtonOf("חיפוש");
    private readonly Button more = ButtonOf("תוצאות נוספות");
    private readonly Button browser = ButtonOf("חיפוש בדפדפן");
    private readonly CheckedListBox results = new() { Dock = DockStyle.Fill, CheckOnClick = true, HorizontalScrollbar = true };
    private readonly ListBox downloads = new() { Dock = DockStyle.Fill, HorizontalScrollbar = true };
    private readonly Label status = new() { AutoSize = true, Text = "מכין את מנוע ההורדה..." };
    private readonly Label searchStatus = new() { AutoSize = true };
    private readonly Label updateStatus = new() { AutoSize = true };
    private readonly Label destination = new() { AutoSize = true, MaximumSize = new(580, 0) };
    private readonly Button retry = ButtonOf("נסה שוב");
    private readonly Button previous = ButtonOf("שימוש זמני בגרסה הקודמת");
    private readonly ComboBox mode = Choice("וידאו", "שמע");
    private readonly ComboBox quality = Choice("מיטבית", "2160", "1080", "720", "480", "360");
    private readonly CheckBox collection = Check("הורדת פלייליסט או ערוץ");
    private readonly CheckBox archive = Check("מניעת כפילויות");
    private readonly CheckBox subs = Check("כתוביות");
    private readonly CheckBox thumbnail = Check("תמונה ממוזערת");
    private readonly CheckBox open = Check("פתיחת תיקייה בסיום");
    private readonly CheckBox subfolder = Check("תיקיית משנה");
    private readonly CheckBox autoUpdate = Check("התקנת עדכון ביציאה רגילה");
    private readonly ComboBox video = Choice("mp4", "mkv", "webm");
    private readonly ComboBox sound = Choice("mp3", "m4a", "opus", "wav", "flac");
    private readonly ComboBox audioQuality = Choice("0", "2", "5", "9");
    private readonly ComboBox parallel = Choice("1", "2", "3", "4");
    private readonly TextBox items = new() { Width = 95, AccessibleName = "טווח פריטים" };
    private readonly TextBox rate = new() { Width = 75, AccessibleName = "הגבלת מהירות בקילובייט לשנייה" };
    private readonly ProgressBar progressBar = new() { Width = 175 };
    private readonly Label progressText = new() { AutoSize = true };
    private readonly Dictionary<Job, Row> rows = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<string> resultKeys = new(StringComparer.Ordinal);
    private string folder = DefaultFolder, query = "", diagnostic = "";
    private int offset;
    private bool searching, checking, initializing, activeUpdateDownload;
    private CancellationTokenSource? searchCancellation;
    private Engine? engine;
    private string? stagedUpdate;
    private string? stagedDigest;
    private readonly Button install = ButtonOf("הכן עדכון ליציאה");

    private sealed record Settings(Options Download, bool AutoUpdate);
    private sealed class Row(string text)
    {
        public string Text = text;
        public Jobs.Entry? Entry;
        public bool Finished;
        public int Percent;
        public string Progress = "";
        public override string ToString() => Text;
    }

    public MainWindow()
    {
        Text = "נטויד – NetVid";
        Icon = Icon.ExtractAssociatedIcon(Environment.ProcessPath!);
        Font = new("Segoe UI", 11);
        RightToLeft = RightToLeft.Yes;
        RightToLeftLayout = true;
        AutoScaleMode = AutoScaleMode.Dpi;
        MinimumSize = new(820, 620);
        Size = new(1020, 780);
        StartPosition = FormStartPosition.CenterScreen;
        http.DefaultRequestHeaders.UserAgent.ParseAdd("NetVid/0.1");
        setup = new(http, Path.Combine(Home, "components"));
        jobs = new(RunJob);
        var root = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new(16), ColumnCount = 1, RowCount = 9 };
        foreach (var style in new[] { SizeType.AutoSize, SizeType.AutoSize, SizeType.AutoSize, SizeType.Percent,
            SizeType.AutoSize, SizeType.Percent, SizeType.AutoSize, SizeType.AutoSize, SizeType.AutoSize })
            root.RowStyles.Add(new(style, style == SizeType.Percent ? 50 : 0));
        Controls.Add(root);
        root.Controls.Add(RowOf(input, ButtonOf("הדבקה", () => { if (Clipboard.ContainsText()) input.Text = Clipboard.GetText().Trim(); }), action), 0, 0);
        root.Controls.Add(RowOf(mode, LabelOf("איכות"), quality, ButtonOf("שינוי תיקייה", PickFolder),
            ButtonOf("פתיחת תיקייה", () => OpenFolder(folder)), ButtonOf("תיקיית ברירת מחדל", () => SetFolder(DefaultFolder)), destination), 0, 1);
        var advanced = RowOf(collection, archive, subs, thumbnail, open, subfolder, autoUpdate,
            LabelOf("וידאו"), video, LabelOf("שמע"), sound, LabelOf("איכות שמע"), audioQuality,
            LabelOf("מקבילות"), parallel, LabelOf("טווח פריטים"), items, LabelOf("הגבלת KB/s"), rate);
        advanced.Visible = false;
        root.Controls.Add(RowOf(ButtonOf("אפשרויות מתקדמות", () => advanced.Visible = !advanced.Visible), advanced), 0, 2);
        root.Controls.Add(results, 0, 3);
        root.Controls.Add(RowOf(ButtonOf("הורדת תוצאות מסומנות", () => Queue(results.CheckedItems.Cast<Result>().Select(r => r.Url))),
            more, ButtonOf("ביטול חיפוש", () => searchCancellation?.Cancel()), browser, searchStatus), 0, 4);
        root.Controls.Add(downloads, 0, 5);
        root.Controls.Add(RowOf(ButtonOf("ביטול הורדה נבחרת", CancelSelected), ButtonOf("ביטול כל התור", CancelAll), progressBar, progressText), 0, 6);
        root.Controls.Add(RowOf(status, retry, previous, ButtonOf("פרטי תקלה", Diagnostics)), 0, 7);
        root.Controls.Add(RowOf(updateStatus, ButtonOf("בדיקת עדכון", () => _ = CheckUpdate(true)), install), 0, 8);
        retry.Hide();
        previous.Hide();
        install.Hide();
        more.Enabled = browser.Enabled = false;
        action.Click += (_, _) => Act();
        more.Click += (_, _) => _ = Find(true);
        browser.Click += (_, _) => Launch(Search.Google(query).AbsoluteUri);
        retry.Click += (_, _) => _ = Prepare();
        previous.Click += (_, _) =>
        {
            if (previous.Tag is Engine fallback) Activate(fallback, "מנוע ההורדה מוכן • גרסה קודמת");
        };
        input.TextChanged += (_, _) => action.Text = Search.Link(input.Text) is null ? "חיפוש" : "הורדה";
        input.KeyDown += (_, e) => { if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; Act(); } };
        downloads.SelectedIndexChanged += (_, _) => ShowProgress();
        LoadSettings();
        SubscribeSettings(advanced.Controls.Cast<Control>().Concat([mode, quality]));
        Shown += (_, _) => BeginInvoke(new Action(() => { _ = Prepare(); _ = CheckUpdate(false); }));
        FormClosing += (_, e) =>
        {
            if (rows.Values.Any(r => !r.Finished) || searching)
            {
                if (MessageBox.Show(this, "לבטל את הפעולות הפעילות ולצאת?", Text, MessageBoxButtons.YesNo) != DialogResult.Yes)
                {
                    e.Cancel = true;
                    return;
                }
            }
            lifetime.Cancel();
            jobs.CancelAll();
            if (stagedUpdate is not null && !rows.Values.Any(r => !r.Finished) && !searching)
                StartReplacement(stagedUpdate, stagedDigest!);
        };
    }

    private static Button ButtonOf(string text, Action? click = null)
    {
        var button = new Button { Text = text, AutoSize = true, Padding = new(5, 2, 5, 2) };
        if (click is not null) button.Click += (_, _) => click();
        return button;
    }
    private static Label LabelOf(string text) => new() { Text = text, AutoSize = true, Margin = new(4, 9, 4, 3) };
    private static CheckBox Check(string text) => new() { Text = text, AutoSize = true };
    private static ComboBox Choice(params string[] choices)
    {
        var box = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 100 };
        box.Items.AddRange(choices);
        box.SelectedIndex = 0;
        return box;
    }
    private static FlowLayoutPanel RowOf(params Control[] controls)
    {
        var row = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Dock = DockStyle.Fill };
        row.Controls.AddRange(controls);
        return row;
    }

    private void LoadSettings()
    {
        Settings settings = new(new(DefaultFolder), false);
        try { if (File.Exists(SettingsPath)) settings = JsonSerializer.Deserialize<Settings>(File.ReadAllText(SettingsPath)) ?? settings; }
        catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException) { Record("קריאת הגדרות", error); }
        var o = settings.Download;
        folder = destination.Text = o.Folder;
        mode.SelectedIndex = o.Audio ? 1 : 0;
        foreach (var (control, value) in new[] { (quality, o.Quality), (video, o.Video), (sound, o.Sound),
            (audioQuality, o.AudioQuality), (parallel, o.Parallel.ToString()) })
            control.SelectedIndex = Math.Max(0, control.Items.IndexOf(value));
        archive.Checked = o.Archive;
        subs.Checked = o.Subs;
        thumbnail.Checked = o.Thumbnail;
        open.Checked = o.Open;
        subfolder.Checked = o.Subfolder;
        collection.Checked = o.Collection;
        items.Text = o.Items;
        rate.Text = o.Rate;
        autoUpdate.Checked = settings.AutoUpdate;
    }

    private void SubscribeSettings(IEnumerable<Control> controls)
    {
        foreach (var control in controls)
            switch (control)
            {
                case CheckBox box: box.CheckedChanged += (_, _) => Save(); break;
                case ComboBox box: box.SelectedIndexChanged += (_, _) => Save(); break;
                case TextBox box: box.TextChanged += (_, _) => Save(); break;
            }
    }

    private Options Snapshot() => new(folder, mode.SelectedIndex == 1, quality.SelectedIndex == 0 ? "" : quality.Text,
        video.Text, sound.Text, audioQuality.Text, archive.Checked, subs.Checked, thumbnail.Checked, open.Checked,
        collection.Checked, items.Text.Trim(), subfolder.Checked, rate.Text.Trim(), parallel.SelectedIndex + 1);

    private void Save()
    {
        try
        {
            Directory.CreateDirectory(Home);
            var temporary = SettingsPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(new Settings(Snapshot(), autoUpdate.Checked)));
            File.Move(temporary, SettingsPath, true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { Record("שמירת הגדרות", error); }
    }

    private async Task Prepare()
    {
        if (initializing || engine is not null) return;
        initializing = true;
        retry.Hide();
        previous.Hide();
        status.Text = "מכין את מנוע ההורדה...";
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            timeout.CancelAfter(TimeSpan.FromMinutes(8));
            var prepared = await Task.Run(() => setup.Prepare(timeout.Token));
            if (prepared.PreviousYt)
            {
                status.Text = "עדכון המנוע נכשל. קיימת גרסה קודמת שאומתה.";
                previous.Tag = prepared.Engine;
                previous.Show();
                retry.Show();
            }
            else Activate(prepared.Engine, "מנוע ההורדה מוכן");
        }
        catch (Exception error)
        {
            if (lifetime.IsCancellationRequested) return;
            Record("הכנת מנוע ההורדה", error);
            status.Text = "הכנת המנוע נכשלה. ניתן להמשיך בחיפוש או לנסות שוב.";
            retry.Show();
        }
        finally { initializing = false; }
    }

    private void Activate(Engine readyEngine, string message)
    {
        engine = readyEngine;
        status.Text = message;
        previous.Hide();
        retry.Hide();
        jobs.Ready();
    }

    private void Act()
    {
        var text = input.Text.Trim();
        if (text.Length == 0) return;
        var link = Search.Link(text);
        if (link is not null) Queue([link]);
        else if (text.Contains("://", StringComparison.Ordinal)) searchStatus.Text = "יש להדביק קישור HTTPS תקין של YouTube.";
        else _ = Find(false);
    }

    private async Task Find(bool next)
    {
        if (searching) return;
        if (!next)
        {
            query = input.Text.Trim();
            offset = 0;
            results.Items.Clear();
            resultKeys.Clear();
        }
        if (query.Length == 0) return;
        searching = true;
        more.Enabled = false;
        browser.Enabled = true;
        searchStatus.Text = "מחפש בגוגל…";
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        searchCancellation = cancel;
        cancel.CancelAfter(TimeSpan.FromSeconds(20));
        try
        {
            using var searchHttp = new HttpClient();
            searchHttp.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 Chrome/131.0.0.0 Safari/537.36");
            searchHttp.DefaultRequestHeaders.Accept.ParseAdd("text/html");
            searchHttp.DefaultRequestHeaders.AcceptLanguage.ParseAdd("he,en;q=0.8");
            var found = await Task.Run(() => Search.Find(searchHttp, query, offset, cancel.Token));
            var added = 0;
            foreach (var result in found)
                if (resultKeys.Add(Search.Key(result.Url))) { results.Items.Add(result); added++; }
            offset += 20;
            more.Enabled = added > 0;
            searchStatus.Text = added > 0 ? $"{results.Items.Count} תוצאות" : "אין תוצאות נוספות בעמוד הזה.";
        }
        catch (Exception error)
        {
            if (lifetime.IsCancellationRequested) return;
            Record("חיפוש Google", error);
            searchStatus.Text = error is OperationCanceledException ? "החיפוש בוטל או שזמן ההמתנה הסתיים." : "לא ניתן לקרוא את תוצאות Google. אפשר לחפש בדפדפן ולהדביק קישור.";
            more.Enabled = next;
        }
        finally { searching = false; searchCancellation = null; }
    }

    private void Queue(IEnumerable<Uri> urls)
    {
        var links = urls.ToArray();
        if (links.Length == 0) return;
        var o = Snapshot();
        if (!Regex.IsMatch(o.Items, @"^[0-9,:\- ]*$") || !Regex.IsMatch(o.Rate, @"^[0-9]{0,8}$"))
        {
            MessageBox.Show(this, "יש להזין הגבלת מהירות מספרית וטווח פריטים תקין, למשל 1:10.", Text);
            return;
        }
        if (!Writable(o.Folder))
        {
            MessageBox.Show(this, "אין אפשרות לכתוב לתיקייה הנבחרת. יש לבחור תיקייה אחרת.", Text);
            PickFolder();
            o = Snapshot();
            if (!Writable(o.Folder)) return;
        }
        foreach (var url in links)
        {
            var bulk = url.AbsolutePath == "/playlist" || Regex.IsMatch(url.AbsolutePath, @"^/(?:@|channel/|user/|c/)");
            if (bulk && !o.Collection || o.Collection && (bulk || url.Query.Contains("list=", StringComparison.Ordinal)))
            {
                if (MessageBox.Show(this, "הקישור עשוי לכלול סרטונים רבים. להוסיף את האוסף לתור?", Text,
                    MessageBoxButtons.YesNo) != DialogResult.Yes) continue;
            }
            var job = new Job(url, o with { Collection = o.Collection || bulk });
            var row = new Row("ממתין • " + Search.Key(url));
            rows.Add(job, row);
            downloads.Items.Add(row);
            row.Entry = jobs.Add(job);
            if (downloads.SelectedIndex < 0) downloads.SelectedIndex = 0;
        }
    }

    private static bool Writable(string target)
    {
        try
        {
            if (!Directory.Exists(target)) return false;
            using var probe = new FileStream(Path.Combine(target, $".NetVid-{Guid.NewGuid():N}"), FileMode.CreateNew,
                FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException) { return false; }
    }

    private async Task RunJob(Job job, CancellationToken token)
    {
        var row = rows[job];
        SetRow(row, "מוריד • " + Search.Key(job.Url));
        try
        {
            IProgress<string> progress = new Progress<string>(line =>
            {
                if (IsDisposed || row.Finished) return;
                var fields = line.Split('|');
                if (fields.Length < 7) return;
                row.Percent = int.TryParse(Regex.Match(fields[^5], @"\d+").Value, out var percent) ? Math.Clamp(percent, 0, 100) : 0;
                row.Progress = $"{fields[^5]} • {fields[^4]} • נותרו {fields[^3]} • פריט {fields[^2]} מתוך {fields[^1]}";
                SetRow(row, "מוריד • " + string.Join('|', fields[1..^5]));
            });
            var result = await Task.Run(() => Download.Run(engine!, job, Path.Combine(Home, "history.txt"), progress.Report, token), token);
            row.Finished = true;
            row.Percent = result.Completed > 0 ? 100 : 0;
            row.Progress = "";
            var summary = $"הורדו {result.Completed} • חסומים (HTTP 418) {result.Blocked} • נכשלו {result.Failed}";
            SetRow(row, result.Problem.Length > 0 ? summary + " • " + result.Problem : summary);
            if (result.Problem.Length > 0) diagnostic = result.Problem;
            if (result.Completed > 0 && job.Options.Open) OpenFolder(job.Options.Folder);
        }
        catch (OperationCanceledException) { row.Finished = true; SetRow(row, "ההורדה בוטלה"); }
        catch (Exception error) { row.Finished = true; Record("הורדה", error); SetRow(row, "ההורדה נכשלה"); }
    }

    private void SetRow(Row row, string text)
    {
        if (IsDisposed) return;
        row.Text = text;
        var index = downloads.Items.IndexOf(row);
        if (index < 0) return;
        downloads.Items[index] = row;
        ShowProgress();
    }

    private void ShowProgress()
    {
        var row = downloads.SelectedItem as Row;
        progressBar.Value = row?.Percent ?? 0;
        progressText.Text = row?.Progress ?? "";
    }

    private void CancelRow(Row row)
    {
        if (row.Finished || row.Entry is null) return;
        var started = row.Entry.Started;
        jobs.Cancel(row.Entry);
        if (!started) row.Finished = true;
        SetRow(row, started ? "מבטל הורדה…" : "הבקשה הממתינה בוטלה");
    }

    private void CancelSelected()
    {
        if (downloads.SelectedItem is Row row) CancelRow(row);
    }

    private void CancelAll()
    {
        foreach (var row in rows.Values) CancelRow(row);
    }

    private void PickFolder()
    {
        using var dialog = new FolderBrowserDialog { SelectedPath = folder, Description = "בחירת תיקיית הורדה" };
        if (dialog.ShowDialog(this) == DialogResult.OK) SetFolder(dialog.SelectedPath);
    }
    private void SetFolder(string path) { folder = destination.Text = path; Save(); }
    private void OpenFolder(string path) { if (Directory.Exists(path)) Launch(path); }
    private void Launch(string target)
    {
        try { Process.Start(new ProcessStartInfo(target) { UseShellExecute = true }); }
        catch (Exception error) { Record("פתיחה", error); MessageBox.Show(this, "לא ניתן לפתוח את היעד.", Text); }
    }
    private void Record(string step, Exception error) =>
        diagnostic = $"NetVid {CurrentVersion}\r\nפעולה: {step}\r\nסוג תקלה: {error.GetType().Name}" +
            (error is HttpRequestException h && h.StatusCode is { } code ? $"\r\nHTTP {(int)code}" : "");

    private void Diagnostics()
    {
        using var dialog = new Form { Text = "פרטי תקלה", RightToLeft = RightToLeft.Yes, RightToLeftLayout = true,
            StartPosition = FormStartPosition.CenterParent, Size = new(480, 260) };
        var details = new TextBox { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true,
            Text = diagnostic.Length == 0 ? "אין פרטי תקלה." : diagnostic };
        var copy = ButtonOf("העתקת דוח", () => Clipboard.SetText(details.Text));
        copy.Dock = DockStyle.Bottom;
        dialog.Controls.Add(details);
        dialog.Controls.Add(copy);
        dialog.ShowDialog(this);
    }

    private static (Version Number, int Beta) ReleaseVersion(string tag)
    {
        var parts = tag.TrimStart('v').Split("-beta.", 2, StringSplitOptions.None);
        return (Version.Parse(parts[0]), parts.Length == 1 ? int.MaxValue : int.Parse(parts[1]));
    }

    private async Task CheckUpdate(bool manual)
    {
        if (checking || activeUpdateDownload) return;
        checking = true;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(20));
            var release = await Task.Run(() => setup.Latest("MOSHHHHHH/NetVid", timeout.Token, true));
            if (ReleaseVersion(release.Tag).CompareTo(ReleaseVersion(CurrentVersion)) <= 0)
            {
                if (manual) updateStatus.Text = "הגרסה מעודכנת.";
                return;
            }
            var asset = release.Assets.Single(a => a.Name == "NetVid.exe");
            updateStatus.Text = $"עדכון זמין {release.Tag}";
            install.Click -= Install;
            install.Tag = asset;
            install.Click += Install;
            install.Show();
            if (autoUpdate.Checked) await Stage(asset);
        }
        catch (Exception error)
        {
            if (lifetime.IsCancellationRequested) return;
            Record("בדיקת עדכון", error);
            if (manual) updateStatus.Text = "בדיקת העדכון נכשלה.";
        }
        finally { checking = false; }
    }

    private async void Install(object? sender, EventArgs e)
    {
        if (install.Tag is EngineSetup.Asset asset) await Stage(asset);
    }

    private async Task Stage(EngineSetup.Asset asset)
    {
        if (activeUpdateDownload) return;
        activeUpdateDownload = true;
        install.Enabled = false;
        try
        {
            Directory.CreateDirectory(Home);
            var path = Path.Combine(Home, "update-" + Guid.NewGuid().ToString("N") + ".exe");
            await setup.Fetch(asset, path, lifetime.Token);
            stagedUpdate = path;
            stagedDigest = asset.Digest![7..];
            updateStatus.Text = "העדכון מוכן להתקנה לאחר יציאה רגילה.";
            install.Hide();
        }
        catch (Exception error)
        {
            if (!lifetime.IsCancellationRequested) { Record("הורדת עדכון", error); updateStatus.Text = "הכנת העדכון נכשלה."; }
        }
        finally { activeUpdateDownload = false; install.Enabled = true; }
    }

    private void StartReplacement(string staged, string digest)
    {
        var powershell = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
        var start = new ProcessStartInfo(powershell) { UseShellExecute = false, CreateNoWindow = true };
        start.Environment["NETVID_STAGED"] = staged;
        start.Environment["NETVID_DIGEST"] = digest;
        start.Environment["NETVID_TARGET"] = Environment.ProcessPath!;
        start.Environment["NETVID_PID"] = Environment.ProcessId.ToString();
        const string script = """
            $ErrorActionPreference = 'Stop'
            $p = Get-Process -Id ([int]$env:NETVID_PID) -ErrorAction SilentlyContinue
            if ($p -and !$p.WaitForExit(60000)) { exit 1 }
            if ((Get-FileHash -LiteralPath $env:NETVID_STAGED).Hash -ne $env:NETVID_DIGEST) { exit 1 }
            $tmp = $env:NETVID_TARGET + '.' + [Guid]::NewGuid().ToString('N') + '.tmp'
            try {
                [IO.File]::Copy($env:NETVID_STAGED, $tmp)
                [IO.File]::Replace($tmp, $env:NETVID_TARGET, ($env:NETVID_TARGET + '.bak'))
                [IO.File]::Delete($env:NETVID_STAGED)
            } finally {
                if ([IO.File]::Exists($tmp)) { [IO.File]::Delete($tmp) }
            }
            """;
        foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-WindowStyle", "Hidden", "-EncodedCommand",
            Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(script)) })
            start.ArgumentList.Add(arg);
        try { Process.Start(start)?.Dispose(); }
        catch (Exception error) { Record("הפעלת עדכון", error); }
    }
}
