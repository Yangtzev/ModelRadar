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
        public string Round { get; private set; }
        public DateTime FetchedAtUtc { get; private set; }
        public IList<string> Levels { get; private set; }
        public IList<BenchmarkModel> Models { get; private set; }
        public bool IsBundled { get; private set; }

        internal BenchmarkSnapshot(Family family, string round, DateTime fetchedAtUtc,
            IEnumerable<string> levels, IEnumerable<BenchmarkModel> models, bool isBundled)
        {
            Family = family;
            Round = round;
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
        public double? CostUsd { get; private set; }
        public double? Minutes { get; private set; }

        internal BenchmarkCell(double score, double? costUsd, double? minutes)
        {
            Score = score;
            CostUsd = costUsd;
            Minutes = minutes;
        }
    }

    public sealed class BenchmarkStore
    {
        private const string GeminiOrigin = "https://geminiradar.com";
        private const string GptOrigin = "https://codexradar.com";
        private const string GptFeed = GptOrigin + "/data/codex-four-task-summary.json";
        private const string GeminiFeed = GeminiOrigin + "/model-iq-data.json";
        private const string GeminiPage = GeminiOrigin + "/model-iq/";
        private const int FeedLimit = 512 * 1024;
        private const int CacheLimit = 96 * 1024;
        private static readonly string[] Efforts = { "ultra", "max", "xhigh", "high", "medium", "low" };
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
            try
            {
                lock (cacheGate)
                {
                    string path = CachePath(family);
                    FileInfo file = new FileInfo(path);
                    if (file.Exists && file.Length <= CacheLimit)
                    {
                        return ReadSnapshot(family, File.ReadAllText(path, Encoding.UTF8), false);
                    }
                }
            }
            catch (IOException) { }
            catch (InvalidDataException) { }
            catch (UnauthorizedAccessException) { }
            catch (FormatException) { }
            catch (ArgumentException) { }

            return ReadSnapshot(family, family == Family.Gemini
                ? BundledSnapshots.Gemini : BundledSnapshots.Gpt, true);
        }

        public Task<BenchmarkSnapshot> RefreshAsync(Family family)
        {
            return Task.Run(() =>
            {
                var snapshot = family == Family.Gemini ? RefreshGemini() : ParseGpt(Download(GptFeed));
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

        private static byte[] Download(string url)
        {
            var request = (HttpWebRequest)WebRequest.Create(url);
            request.AllowAutoRedirect = false;
            request.AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate;
            request.Timeout = 10000;
            request.ReadWriteTimeout = 8000;
            request.MaximumResponseHeadersLength = 32;
            request.UserAgent = "RadarTray/1.0";
            request.CachePolicy = new HttpRequestCachePolicy(HttpRequestCacheLevel.Revalidate);

            using (var response = (HttpWebResponse)request.GetResponse())
            {
                if (response.StatusCode != HttpStatusCode.OK || response.ContentLength > FeedLimit)
                {
                    throw new InvalidDataException("Invalid benchmark response.");
                }

                using (var stream = response.GetResponseStream())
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
            }
        }

        private static BenchmarkSnapshot RefreshGemini()
        {
            byte[] scoreBytes = Download(GeminiFeed);
            byte[] metricBytes = null;
            try
            {
                var page = Encoding.UTF8.GetString(Download(GeminiPage));
                Match script = GeminiScriptPath.Match(page);
                if (script.Success)
                {
                    var scriptText = Encoding.UTF8.GetString(Download(GeminiOrigin + script.Groups[1].Value));
                    Match metrics = GeminiMetricsPath.Match(scriptText);
                    if (metrics.Success)
                    {
                        metricBytes = Download(GeminiOrigin + metrics.Groups[1].Value);
                    }
                }
            }
            catch (WebException) { }
            catch (IOException) { }
            catch (InvalidDataException) { }

            return ParseGemini(scoreBytes, metricBytes);
        }

        internal static BenchmarkSnapshot ParseGemini(byte[] scoreBytes, byte[] metricBytes)
        {
            var input = ParseJson(scoreBytes);
            var round = AsObject(Field(input, "round"));
            if (Number(Field(input, "schema")) != 1 || Number(Field(round, "score_max")) != 150)
            {
                throw new InvalidDataException("Unsupported Gemini benchmark format.");
            }

            var tasks = Objects(Field(input, "tasks")).Select(task => ValueText(Field(task, "id")))
                .Where(id => id.Length > 0).Distinct().ToArray();
            var metrics = GeminiMetrics(metricBytes, scoreBytes, ValueText(Field(round, "id")), tasks);
            var models = new Dictionary<string, Dictionary<string, BenchmarkCell>>(StringComparer.Ordinal);
            foreach (var model in Objects(Field(input, "models")))
            {
                string name = ValueText(Field(model, "name"));
                foreach (var variant in Objects(Field(model, "variants")))
                {
                    string level = ValueText(Field(variant, "effort"));
                    double? score = Number(Field(variant, "score"));
                    if (!IsEntry(name, level, score))
                    {
                        continue;
                    }

                    Tuple<double?, double?> metric;
                    metrics.TryGetValue(ValueText(Field(variant, "id")), out metric);
                    AddCell(models, name, level, new BenchmarkCell(score.Value,
                        metric == null ? null : metric.Item1, metric == null ? null : metric.Item2 / 60));
                }
            }

            return CreateSnapshot(Family.Gemini, CompletedLabel(Field(round, "completed_at")),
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

        internal static BenchmarkSnapshot ParseGpt(byte[] bytes)
        {
            var input = ParseJson(bytes);
            if (ValueText(Field(input, "protocol")) != "codex-four-weighted-150-v2")
            {
                throw new InvalidDataException("Unsupported GPT benchmark format.");
            }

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
                if (!IsEntry(name, level, score))
                {
                    continue;
                }

                double? cost = Number(Field(entry, "cost_usd"));
                double? seconds = Number(Field(entry, "model_elapsed_seconds"));
                AddCell(models, name, level, new BenchmarkCell(score.Value,
                    cost >= 0 ? cost : null, seconds > 0 ? seconds / 60 : null));
            }

            var interval = AsObject(Field(input, "author_test_interval"));
            return CreateSnapshot(Family.Gpt, CompletedLabel(Field(interval, "completed_at")),
                DateTime.UtcNow, models, false);
        }

        private static string CompletedLabel(object timestamp)
        {
            DateTimeOffset time;
            return DateTimeOffset.TryParse(ValueText(timestamp), Invariant, DateTimeStyles.AssumeUniversal, out time)
                ? "本轮完成于 " + time.ToOffset(TimeSpan.FromHours(8)).ToString("yyyy-MM-dd HH:mm", Invariant)
                    + "（北京时间）"
                : String.Empty;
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
                && Efforts.Contains(effort) && score >= 0 && score <= 150;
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

        private static BenchmarkSnapshot CreateSnapshot(Family family, string round, DateTime fetchedAtUtc,
            Dictionary<string, Dictionary<string, BenchmarkCell>> rows, bool bundled)
        {
            if (rows.Count == 0 || rows.Count > 200)
            {
                throw new InvalidDataException("Invalid number of scored benchmark models.");
            }

            var models = rows.Select(row => new BenchmarkModel(row.Key, row.Value))
                .OrderByDescending(model => model.Mean).ThenBy(model => model.Name, StringComparer.Ordinal);
            var levels = Efforts.Where(effort => rows.Values.Any(cells => cells.ContainsKey(effort)));
            return new BenchmarkSnapshot(family, round, fetchedAtUtc, levels, models, bundled);
        }

        private static Dictionary<string, object> ParseJson(byte[] bytes)
        {
            try
            {
                var parser = new JavaScriptSerializer { MaxJsonLength = FeedLimit, RecursionLimit = 24 };
                var input = AsObject(parser.DeserializeObject(Encoding.UTF8.GetString(bytes).TrimStart('\uFEFF')));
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
            var text = new StringBuilder("RadarTray/1\n");
            text.Append(snapshot.FetchedAtUtc.ToString("o", Invariant)).Append('\n');
            text.Append(snapshot.Round).Append('\n');
            foreach (var model in snapshot.Models)
            {
                foreach (var cell in model.Cells)
                {
                    text.Append(model.Name).Append('\t').Append(cell.Key).Append('\t')
                        .Append(cell.Value.Score.ToString("R", Invariant)).Append('\t')
                        .Append(NumberText(cell.Value.CostUsd)).Append('\t')
                        .Append(NumberText(cell.Value.Minutes)).Append('\n');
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
                if (reader.ReadLine() != "RadarTray/1" || !DateTime.TryParseExact(reader.ReadLine(), "o", Invariant,
                    DateTimeStyles.RoundtripKind, out fetched) || fetched.Kind != DateTimeKind.Utc)
                {
                    throw new InvalidDataException("Invalid benchmark cache header.");
                }

                string round = reader.ReadLine();
                if (round == null || round.Length > 120 || round.Any(Char.IsControl))
                {
                    throw new InvalidDataException("Invalid benchmark cache round.");
                }

                var rows = new Dictionary<string, Dictionary<string, BenchmarkCell>>(StringComparer.Ordinal);
                string line;
                while ((line = reader.ReadLine()) != null)
                {
                    var columns = line.Split('\t');
                    if (columns.Length != 5 || !IsEntry(columns[0], columns[1], Number(columns[2])))
                    {
                        throw new InvalidDataException("Invalid benchmark cache entry.");
                    }
                    AddCell(rows, columns[0], columns[1], new BenchmarkCell(Number(columns[2]).Value,
                        Number(columns[3]), Number(columns[4])));
                }
                return CreateSnapshot(family, round, fetched, rows, bundled);
            }
        }
    }
}
