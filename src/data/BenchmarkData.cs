using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Cache;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace RadarTray
{
    public enum Family { Gemini, Gpt }

    public sealed class BenchmarkSnapshot
    {
        public Family Family { get; private set; }
        public DateTime RoundAtUtc { get; private set; }
        public int TaskCount { get; private set; }
        public DateTime FetchedAtUtc { get; private set; }
        public IList<string> Levels { get; private set; }
        public IList<BenchmarkModel> Models { get; private set; }
        public bool IsBundled { get; private set; }

        internal BenchmarkSnapshot(Family family, DateTime roundAtUtc, int taskCount, DateTime fetchedAtUtc,
            IEnumerable<string> levels, IEnumerable<BenchmarkModel> models, bool isBundled)
        {
            Family = family;
            RoundAtUtc = roundAtUtc;
            TaskCount = taskCount;
            FetchedAtUtc = fetchedAtUtc;
            Levels = new ReadOnlyCollection<string>(levels.ToArray());
            Models = new ReadOnlyCollection<BenchmarkModel>(models.ToArray());
            IsBundled = isBundled;
        }
    }

    public sealed class BenchmarkModel
    {
        public string Name { get; private set; }
        public double Mean { get; private set; }
        public IDictionary<string, BenchmarkCell> Cells { get; private set; }

        internal BenchmarkModel(string name, IDictionary<string, BenchmarkCell> cells)
        {
            Name = name;
            Mean = cells.Values.Average(c => c.Score);
            Cells = new ReadOnlyDictionary<string, BenchmarkCell>(cells);
        }
    }

    public sealed class BenchmarkCell
    {
        public double Score { get; private set; }
        public double DisplayScore { get; private set; }
        public double? CostUsd { get; private set; }
        public double? Minutes { get; private set; }

        internal BenchmarkCell(double score, double? costUsd, double? minutes, double? displayScore = null)
        {
            Score = score;
            DisplayScore = displayScore ?? score;
            CostUsd = costUsd;
            Minutes = minutes;
        }
    }

    public sealed class BenchmarkStore
    {
        private const string GeminiOrigin = "https://geminiradar.com";
        private const string GptOrigin = "https://codexradar.com";
        private const string GeminiFeed = GeminiOrigin + "/model-iq-data.json";
        private const string GeminiSupplement = GeminiOrigin + "/model-iq-nailong.json";
        private const string GeminiPage = GeminiOrigin + "/model-iq/";
        private const int FeedLimit = 512 * 1024;
        private const int CacheLimit = 96 * 1024;
        private static readonly string[] Efforts = { "persistent", "ultra", "max", "xhigh", "high", "medium", "low" };
        private static readonly Regex GptOverview = new Regex(
            "<script\\b[^>]{0,512}\\bid\\s*=\\s*[\"']home-overview-data[\"'][^>]{0,512}>",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;
        private static readonly Regex GeminiScriptPath = new Regex(
            "[\"'](/assets/model-iq(?:-[a-z0-9]+)?\\.m?js(?:\\?v=[a-z0-9]+)?)[\"']",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        private static readonly Regex GeminiMetricsPath = new Regex(
            "[\"'](/assets/model-iq-metrics(?:-[a-z0-9]+)?\\.json(?:\\?v=[a-z0-9]+)?)[\"']",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        private readonly string appDataPath;
        private readonly object cacheGate = new object();

        static BenchmarkStore()
        {
            // Opt into TLS 1.2 because the legacy compiler defaults to older TLS versions.
            ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12;
        }

        public BenchmarkStore(string appDataPath)
        {
            this.appDataPath = appDataPath;
        }

        public static string SourceUrl(Family family)
        {
            return family == Family.Gemini ? GeminiPage : GptOrigin + "/#iq";
        }

        public BenchmarkSnapshot Load(Family family)
        {
            var bundled = ReadSnapshot(family, family == Family.Gemini
                ? BundledSnapshots.Gemini : BundledSnapshots.Gpt, true);
            try
            {
                lock (cacheGate)
                {
                    string path = CachePath(family);
                    FileInfo file = new FileInfo(path);
                    if (file.Exists && file.Length <= CacheLimit)
                    {
                        var cached = ReadSnapshot(family, File.ReadAllText(path, Encoding.UTF8), false);
                        return IsOlder(cached, bundled) ? bundled : cached;
                    }
                }
            }
            catch (IOException) { }
            catch (InvalidDataException) { }
            catch (UnauthorizedAccessException) { }
            catch (FormatException) { }
            catch (ArgumentException) { }

            return bundled;
        }

        internal static bool IsOlder(BenchmarkSnapshot candidate, BenchmarkSnapshot current)
        {
            return candidate.RoundAtUtc < current.RoundAtUtc ||
                (candidate.RoundAtUtc == current.RoundAtUtc && candidate.TaskCount < current.TaskCount);
        }

        public Task<BenchmarkSnapshot> RefreshAsync(Family family, BenchmarkSnapshot current = null)
        {
            return Task.Run(() =>
            {
                var snapshot = family == Family.Gemini ? RefreshGemini() : Fetch(GptOrigin + "/", ReadGptPage);
                if (IsOlder(snapshot, current ?? Load(family)))
                    throw new InvalidDataException("The server returned an earlier leaderboard.");
                Save(snapshot);
                return snapshot;
            });
        }

        private string CachePath(Family family)
        {
            return Path.Combine(appDataPath, family == Family.Gemini ? "gemini.snapshot" : "gpt.snapshot");
        }

        private void Save(BenchmarkSnapshot snapshot)
        {
            lock (cacheGate)
            {
                string path = CachePath(snapshot.Family);
                string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    Directory.CreateDirectory(appDataPath);
                    File.WriteAllText(temporary, WriteSnapshot(snapshot), new UTF8Encoding(false));
                    if (File.Exists(path))
                    {
                        File.Replace(temporary, path, null);
                    }
                    else
                    {
                        File.Move(temporary, path);
                    }
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
                finally
                {
                    try { File.Delete(temporary); }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
            }
        }

        private static T Fetch<T>(string url, Func<Stream, T> read)
        {
            var request = (HttpWebRequest)WebRequest.Create(url);
            request.AllowAutoRedirect = false;
            request.AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate;
            request.Timeout = 10000;
            request.ReadWriteTimeout = 8000;
            request.MaximumResponseHeadersLength = 32;
            request.UserAgent = "ModelRadar/1.0.2";
            request.CachePolicy = new HttpRequestCachePolicy(HttpRequestCacheLevel.NoCacheNoStore);

            using (var response = (HttpWebResponse)request.GetResponse())
            {
                if (response.StatusCode != HttpStatusCode.OK)
                {
                    throw new InvalidDataException("Invalid benchmark response.");
                }

                using (var stream = response.GetResponseStream())
                    return read(stream);
            }
        }

        private static byte[] Download(string url)
        {
            return Fetch(url, stream =>
            {
                using (var output = new MemoryStream())
                {
                    var buffer = new byte[8192];
                    int length;
                    while ((length = stream.Read(buffer, 0, buffer.Length)) != 0)
                    {
                        if (output.Length + length > FeedLimit)
                        {
                            throw new InvalidDataException("The benchmark response is too large.");
                        }
                        output.Write(buffer, 0, length);
                    }
                    return output.ToArray();
                }
            });
        }

        // The published leaderboard is near the top of the page. Stop before the
        // remaining HTML and the unrelated historical and per-task data.
        internal static BenchmarkSnapshot ReadGptPage(Stream stream)
        {
            using (var reader = new StreamReader(stream, Encoding.UTF8, true, 8192, true))
            {
                var buffer = new char[8192];
                var json = new StringBuilder();
                string carry = String.Empty;
                bool found = false;
                int count;
                int scanned = 0;
                while ((count = reader.Read(buffer, 0, buffer.Length)) > 0)
                {
                    scanned += count;
                    if (scanned > 2 * 1024 * 1024) break;
                    string chunk = carry + new string(buffer, 0, count);
                    if (!found)
                    {
                        Match marker = GptOverview.Match(chunk);
                        if (!marker.Success)
                        {
                            carry = chunk.Substring(Math.Max(0, chunk.Length - 1100));
                            continue;
                        }
                        found = true;
                        chunk = chunk.Substring(marker.Index + marker.Length);
                    }
                    const string endTag = "</script>";
                    int end = chunk.IndexOf(endTag, StringComparison.OrdinalIgnoreCase);
                    if (end >= 0)
                    {
                        json.Append(chunk, 0, end);
                        return ParseGpt(json.ToString());
                    }
                    int consumed = Math.Max(0, chunk.Length - endTag.Length + 1);
                    json.Append(chunk, 0, consumed);
                    if (json.Length > FeedLimit) break;
                    carry = chunk.Substring(consumed);
                }
            }
            throw new InvalidDataException("Missing or incomplete published GPT leaderboard.");
        }

        private static BenchmarkSnapshot RefreshGemini()
        {
            var page = Encoding.UTF8.GetString(Download(GeminiPage));
            Match script = GeminiScriptPath.Match(page);
            if (!script.Success) throw new InvalidDataException("Gemini leaderboard script not found.");
            var scriptText = Encoding.UTF8.GetString(Download(GeminiOrigin + script.Groups[1].Value));
            byte[] scoreBytes = Download(GeminiFeed);
            byte[] supplement = scriptText.Contains("nailong-heat") ? Download(GeminiSupplement) : null;
            byte[] metricBytes = null;
            try
            {
                Match metrics = GeminiMetricsPath.Match(scriptText);
                if (metrics.Success) metricBytes = Download(GeminiOrigin + metrics.Groups[1].Value);
            }
            catch (WebException) { }
            catch (IOException) { }
            catch (InvalidDataException) { }

            return ParseGemini(scoreBytes, metricBytes, supplement);
        }

        // A separately published fifth task supersedes the four-task score only
        // when it is final and belongs to these exact source bytes.
        private static Dictionary<string, Dictionary<string, object>> GeminiTotals(
            byte[] supplement, byte[] scoreBytes, string roundId)
        {
            if (supplement == null) return null;
            var input = ParseJson(supplement);
            if (Number(Field(input, "schema")) != 1 || !(Field(input, "formal") is bool))
                throw new InvalidDataException("Unknown Gemini publication format.");
            if (!(bool)Field(input, "formal") || ValueText(Field(input, "parent")) != roundId) return null;

            var progress = AsObject(Field(input, "progress"));
            var rows = Objects(Field(input, "rows")).ToArray();
            if (rows.Length == 0 || Number(Field(progress, "graded")) != rows.Length ||
                Number(Field(progress, "total")) != rows.Length ||
                !String.Equals(ValueText(Field(input, "fourScoreSha256")), Sha256(scoreBytes), StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Incomplete or mismatched Gemini totals.");

            var totals = new Dictionary<string, Dictionary<string, object>>(StringComparer.Ordinal);
            foreach (var row in rows)
            {
                string key = ValueText(Field(row, "model")) + "-" + ValueText(Field(row, "effort"));
                double? total = Number(Field(row, "total"));
                if (!total.HasValue || total < 0 || total > 150 || totals.ContainsKey(key))
                    throw new InvalidDataException("Invalid Gemini total.");
                totals.Add(key, row);
            }
            return totals;
        }

        internal static BenchmarkSnapshot ParseGemini(byte[] scoreBytes, byte[] metricBytes, byte[] supplement)
        {
            var input = ParseJson(scoreBytes);
            var round = AsObject(Field(input, "round"));
            if (Number(Field(input, "schema")) != 1 || Number(Field(round, "score_max")) != 150)
            {
                throw new InvalidDataException("Unsupported Gemini benchmark format.");
            }

            var tasks = Objects(Field(input, "tasks")).Select(task => ValueText(Field(task, "id")))
                .Where(id => id.Length > 0).Distinct().ToArray();
            string roundId = ValueText(Field(round, "id"));
            var totals = GeminiTotals(supplement, scoreBytes, roundId);
            var metrics = GeminiMetrics(metricBytes, scoreBytes, roundId, tasks);
            var models = new Dictionary<string, Dictionary<string, BenchmarkCell>>(StringComparer.Ordinal);
            foreach (var model in Objects(Field(input, "models")))
            {
                string name = ValueText(Field(model, "name"));
                foreach (var variant in Objects(Field(model, "variants")))
                {
                    string level = ValueText(Field(variant, "effort"));
                    string id = ValueText(Field(variant, "id"));
                    Dictionary<string, object> published = null;
                    if (totals != null && !totals.TryGetValue(id, out published)) continue;
                    double? score = published == null ? Number(Field(variant, "score")) : Number(Field(published, "total"));
                    if (!IsEntry(name, level, score))
                    {
                        continue;
                    }

                    Tuple<double?, double?> metric;
                    metrics.TryGetValue(id, out metric);
                    double? cost = metric == null ? null : metric.Item1;
                    double? seconds = metric == null ? null : metric.Item2;
                    if (published != null)
                    {
                        var extra = AsObject(Field(published, "nailong"));
                        double? extraCost = Number(Field(extra, "usd"));
                        double? extraTime = Number(Field(extra, "seconds"));
                        cost = extraCost >= 0 ? cost + extraCost : null;
                        seconds = extraTime >= 0 ? seconds + extraTime : null;
                    }
                    AddCell(models, name, level, new BenchmarkCell(score.Value, cost, seconds / 60));
                }
            }

            if (totals != null && models.Values.Sum(cells => cells.Count) != totals.Count)
                throw new InvalidDataException("Gemini totals contain unknown settings.");
            return CreateSnapshot(Family.Gemini, RoundTime(round), tasks.Length + (totals == null ? 0 : 1),
                DateTime.UtcNow, models, false);
        }

        private static Dictionary<string, Tuple<double?, double?>> GeminiMetrics(
            byte[] metricBytes, byte[] scoreBytes, string roundId, string[] tasks)
        {
            var metrics = new Dictionary<string, Tuple<double?, double?>>(StringComparer.Ordinal);
            if (metricBytes == null || tasks.Length == 0 || roundId.Length == 0)
            {
                return metrics;
            }

            Dictionary<string, object> input;
            try { input = ParseJson(metricBytes); }
            catch (InvalidDataException) { return metrics; }

            if (ValueText(Field(input, "schema")) != "gemini-iq-metrics/1"
                || ValueText(Field(input, "round_id")) != roundId
                || !String.Equals(ValueText(Field(input, "score_source_sha256")), Sha256(scoreBytes),
                    StringComparison.OrdinalIgnoreCase))
            {
                return metrics;
            }

            var grouped = Objects(Field(input, "items")).GroupBy(item => ValueText(Field(item, "variant_id")));
            foreach (var items in grouped)
            {
                var byTask = new Dictionary<string, Dictionary<string, object>>(StringComparer.Ordinal);
                foreach (var item in items)
                {
                    byTask[ValueText(Field(item, "task_id"))] = item;
                }
                if (tasks.All(byTask.ContainsKey))
                {
                    var cost = tasks.Select(task => Number(Field(byTask[task], "api_equivalent_usd"))).ToArray();
                    var elapsed = tasks.Select(task => Number(Field(byTask[task], "duration_seconds"))).ToArray();
                    double? usd = cost.All(x => x >= 0) ? cost.Sum() : null;
                    double? seconds = elapsed.All(x => x > 0) ? elapsed.Sum() : null;
                    metrics[items.Key] = Tuple.Create(usd, seconds);
                }
            }
            return metrics;
        }

        private static BenchmarkSnapshot ParseGpt(string json)
        {
            var overview = ParseJson(json);
            var input = AsObject(Field(overview, "scores"));
            if (String.IsNullOrWhiteSpace(ValueText(Field(input, "round_id"))))
                throw new InvalidDataException("Missing GPT board identifier.");

            var models = new Dictionary<string, Dictionary<string, BenchmarkCell>>(StringComparer.Ordinal);
            foreach (var entry in Objects(Field(input, "rows")))
            {
                string id = ValueText(Field(entry, "model"));
                if (!id.StartsWith("gpt-", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string name = "GPT-" + Invariant.TextInfo.ToTitleCase(id.Substring(4).Replace('-', ' '));
                string level = ValueText(Field(entry, "effort"));
                double? score = Number(Field(entry, "score150"));
                if (Field(entry, "score150") == null) continue;
                if (!IsEntry(name, level, score))
                    throw new InvalidDataException("Unknown GPT model setting or score.");

                double? cost = Number(Field(entry, "cost_usd"));
                double? seconds = Number(Field(entry, "model_elapsed_seconds"));
                // The board supplies its own two-decimal formatting. Keep the full
                // precision for the mean and use the published value for the tile.
                double? display = Number(Field(entry, "score_display"));
                if (display.HasValue && Math.Abs(display.Value - score.Value) > 0.00501)
                    throw new InvalidDataException("Inconsistent GPT display score.");
                AddCell(models, name, level, new BenchmarkCell(score.Value,
                    cost >= 0 ? cost : null, seconds > 0 ? seconds / 60 : null, display));
            }

            var interval = AsObject(Field(input, "model_and_judge_interval")) ?? AsObject(Field(input, "author_test_interval"));
            bool fiveTasks = Object.Equals(Field(AsObject(Field(overview, "nailong")), "published"), true);
            int tasks = fiveTasks ? 5 : (ValueText(Field(input, "round_id")).StartsWith("codex-four-") ? 4 : 0);
            return CreateSnapshot(Family.Gpt, RoundTime(interval), tasks, DateTime.UtcNow, models, false);
        }

        private static DateTime RoundTime(Dictionary<string, object> interval)
        {
            DateTimeOffset time;
            if (!DateTimeOffset.TryParse(ValueText(Field(interval, "completed_at")), Invariant, DateTimeStyles.AssumeUniversal, out time))
                throw new InvalidDataException("Missing leaderboard date.");
            return time.UtcDateTime;
        }

        private static string Sha256(byte[] bytes)
        {
            using (var hash = SHA256.Create())
            {
                return BitConverter.ToString(hash.ComputeHash(bytes)).Replace("-", "");
            }
        }

        private static bool IsEntry(string name, string effort, double? score)
        {
            return name.Length > 0 && name.Length <= 120 && !name.Any(Char.IsControl)
                && effort.Length > 0 && effort.Length <= 24
                && effort.All(c => Char.IsLetterOrDigit(c) || c == '-' || c == '_') && score >= 0 && score <= 150;
        }

        private static void AddCell(Dictionary<string, Dictionary<string, BenchmarkCell>> models,
            string name, string level, BenchmarkCell cell)
        {
            Dictionary<string, BenchmarkCell> cells;
            if (!models.TryGetValue(name, out cells))
            {
                cells = new Dictionary<string, BenchmarkCell>(StringComparer.Ordinal);
                models.Add(name, cells);
            }
            cells[level] = cell;
        }

        private static BenchmarkSnapshot CreateSnapshot(Family family, DateTime roundAtUtc, int taskCount, DateTime fetchedAtUtc,
            Dictionary<string, Dictionary<string, BenchmarkCell>> rows, bool bundled)
        {
            if (rows.Count == 0 || rows.Count > 200)
            {
                throw new InvalidDataException("Invalid number of scored benchmark models.");
            }

            var models = rows.Select(row => new BenchmarkModel(row.Key, row.Value))
                .OrderByDescending(model => model.Mean).ThenBy(model => model.Name, StringComparer.Ordinal);
            var reported = rows.Values.SelectMany(cells => cells.Keys).Distinct().ToArray();
            var levels = Efforts.Intersect(reported).Concat(reported.Except(Efforts));
            return new BenchmarkSnapshot(family, roundAtUtc, taskCount, fetchedAtUtc, levels, models, bundled);
        }

        private static Dictionary<string, object> ParseJson(byte[] bytes)
        {
            return ParseJson(Encoding.UTF8.GetString(bytes).TrimStart('\uFEFF'));
        }

        private static Dictionary<string, object> ParseJson(string json)
        {
            try
            {
                var parser = new JavaScriptSerializer { MaxJsonLength = FeedLimit, RecursionLimit = 24 };
                var input = AsObject(parser.DeserializeObject(json));
                if (input == null)
                {
                    throw new InvalidDataException("Expected a benchmark JSON object.");
                }
                return input;
            }
            catch (ArgumentException ex)
            {
                throw new InvalidDataException("Invalid benchmark JSON.", ex);
            }
            catch (InvalidOperationException ex)
            {
                throw new InvalidDataException("Invalid benchmark JSON.", ex);
            }
        }

        private static Dictionary<string, object> AsObject(object value)
        {
            return value as Dictionary<string, object>;
        }

        private static object Field(Dictionary<string, object> input, string key)
        {
            object value;
            return input != null && input.TryGetValue(key, out value) ? value : null;
        }

        private static IEnumerable<Dictionary<string, object>> Objects(object value)
        {
            return (value as object[] ?? new object[0]).OfType<Dictionary<string, object>>();
        }

        private static string ValueText(object value)
        {
            return value as string ?? String.Empty;
        }

        private static double? Number(object value)
        {
            double parsed;
            if (value != null && !(value is bool)
                && Double.TryParse(Convert.ToString(value, Invariant), NumberStyles.Float, Invariant, out parsed)
                && !Double.IsInfinity(parsed) && !Double.IsNaN(parsed))
            {
                return parsed;
            }
            return null;
        }

        internal static string WriteSnapshot(BenchmarkSnapshot snapshot)
        {
            var text = new StringBuilder("RadarTray/2\n");
            text.Append(snapshot.FetchedAtUtc.ToString("o", Invariant)).Append('\n');
            text.Append(snapshot.RoundAtUtc.ToString("o", Invariant)).Append('\n');
            text.Append(snapshot.TaskCount.ToString(Invariant)).Append('\n');
            foreach (var model in snapshot.Models)
            {
                foreach (var cell in model.Cells)
                {
                    text.Append(model.Name).Append('\t').Append(cell.Key).Append('\t')
                        .Append(cell.Value.Score.ToString("R", Invariant)).Append('\t')
                        .Append(NumberText(cell.Value.CostUsd)).Append('\t')
                        .Append(NumberText(cell.Value.Minutes)).Append('\t')
                        .Append(NumberText(cell.Value.DisplayScore)).Append('\n');
                }
            }
            return text.ToString();
        }

        private static string NumberText(double? number)
        {
            return number.HasValue ? number.Value.ToString("R", Invariant) : String.Empty;
        }

        internal static BenchmarkSnapshot ReadSnapshot(Family family, string snapshot, bool bundled)
        {
            using (var reader = new StringReader(snapshot))
            {
                DateTime fetched;
                // Version 1 stored legacy four-task scores without source metadata.
                if (reader.ReadLine() != "RadarTray/2" || !DateTime.TryParseExact(reader.ReadLine(), "o", Invariant,
                    DateTimeStyles.RoundtripKind, out fetched) || fetched.Kind != DateTimeKind.Utc)
                {
                    throw new InvalidDataException("Invalid benchmark cache header.");
                }

                DateTime round;
                int taskCount;
                if (!DateTime.TryParseExact(reader.ReadLine(), "o", Invariant, DateTimeStyles.RoundtripKind, out round)
                    || round.Kind != DateTimeKind.Utc || !Int32.TryParse(reader.ReadLine(), NumberStyles.None, Invariant, out taskCount)
                    || taskCount < 0 || taskCount > 100 || (round - fetched).TotalMinutes > 10)
                {
                    throw new InvalidDataException("Invalid benchmark cache round.");
                }

                var rows = new Dictionary<string, Dictionary<string, BenchmarkCell>>(StringComparer.Ordinal);
                string line;
                while ((line = reader.ReadLine()) != null)
                {
                    var columns = line.Split('\t');
                    if (columns.Length != 6) throw new InvalidDataException("Invalid benchmark cache row.");
                    double? raw = Number(columns[2]);
                    double? display = Number(columns[5]);
                    if (!IsEntry(columns[0], columns[1], raw) || !display.HasValue || Math.Abs(raw.Value - display.Value) > 0.00501)
                        throw new InvalidDataException("Invalid benchmark cache entry.");
                    AddCell(rows, columns[0], columns[1], new BenchmarkCell(raw.Value, Number(columns[3]), Number(columns[4]), display));
                }
                return CreateSnapshot(family, round, taskCount, fetched, rows, bundled);
            }
        }
    }
}
