using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Chaser
{
    // One-line values, strict keys. Local extensions round-trip. No path, command
    // or environment variable is ever resolved from an imported profile.
    internal sealed class Bag : SortedDictionary<string,string>
    {
        public Bag() : base(StringComparer.OrdinalIgnoreCase) {}
        public string Get(string key, string fallback = "") => TryGetValue(key, out var s) ? s : fallback;
        public bool On(string key) => Get(key) == "1";
        public int Number(string key, int fallback = 0) => int.TryParse(Get(key), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : fallback;
        public Bag Copy() { var b = new Bag(); b.Merge(this); return b; }
        public void Merge(Bag b) { foreach (var p in b) this[p.Key] = p.Value; }
        public bool Same(Bag b) => Count == b.Count && this.All(p => p.Value == b.Get(p.Key, null));
        public static Bag Parse(string text, bool strict = false)
        {
            var b = new Bag();
            foreach (var line in text.TrimStart('\uFEFF').Split('\n'))
            {
                string s = line.Trim();
                if (s.Length == 0 || s[0] == '#' || s[0] == ';') continue;
                int eq = s.IndexOf('=');
                if (eq <= 0) throw new InvalidDataException("badFile");
                string key = s.Substring(0, eq).Trim(), value = s.Substring(eq + 1).Trim();
                if (!Regex.IsMatch(key, @"^[A-Za-z0-9._-]{1,160}$") || value.Length > 8192
                    || value.IndexOfAny(new[]{'\0','\r'}) >= 0 || (strict && b.ContainsKey(key)))
                    throw new InvalidDataException("badFile");
                b[key] = value;
            }
            return b;
        }
        public static Bag Read(string file, bool required = false)
        {
            if (!required && !File.Exists(file)) return new Bag();
            if (new FileInfo(file).Length > 256 * 1024) throw new InvalidDataException("badFile");
            return Parse(File.ReadAllText(file, Files.Utf8), true);
        }
        public string Encode() => string.Join("\r\n", this.Select(p => p.Key + " = " + p.Value)) + "\r\n";
        public void Save(string file)
        {
            string encoded = Encode();
            if (!Parse(encoded,true).Same(this)) throw new InvalidDataException("badFile");
            Files.Write(file, encoded);
        }
    }

    internal static class Files
    {
        public static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);
        public static readonly string Root = Path.GetFullPath(AppDomain.CurrentDomain.BaseDirectory);
        public static string Asset(string name)
        {
            using (var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(name))
            using (var reader = new StreamReader(stream, Utf8)) return reader.ReadToEnd();
        }
        public static string Hash(string file)
        {
            using (var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var sha = SHA256.Create()) return BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "");
        }
        public static string Hash(byte[] bytes)
        {
            using (var sha=SHA256.Create()) return BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-","");
        }
        public static string Id() => Guid.NewGuid().ToString("N");
        public static bool ValidId(string s) => s != null && Regex.IsMatch(s, @"^[0-9a-f]{32}\z");
        public static bool ValidName(string s) => !string.IsNullOrWhiteSpace(s) && s.Length <= 45 && !s.Any(char.IsControl);
        public static bool Nested(string candidate, string parent)
        {
            Func<string,string> norm = s => Path.GetFullPath(s).TrimEnd('\\','/') + "\\";
            return norm(candidate).StartsWith(norm(parent), StringComparison.OrdinalIgnoreCase);
        }
        public static bool InCheckout(string path)
        {
            for (var dir = new DirectoryInfo(path); dir != null; dir = dir.Parent)
                if (File.Exists(Path.Combine(dir.FullName,".larp-root"))) return true;
            return false;
        }
        public static void Plain(string path)
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("unsafePath");
        }
        // Check before creating descendants. A replaced parent could otherwise
        // redirect a new instance into another installation's saves.
        public static void PlainParents(string path)
        {
            for(var d=new DirectoryInfo(path);d!=null;d=d.Parent)
            {
                try {Plain(d.FullName);}
                catch(DirectoryNotFoundException) {}
                catch(FileNotFoundException) {}
            }
        }
        public static void Write(string file, string value)
        {
            string parent = Path.GetDirectoryName(Path.GetFullPath(file));
            PlainParents(parent);
            Directory.CreateDirectory(parent);
            Plain(parent);
            string tmp = Path.Combine(parent, "." + Id() + ".tmp");
            try
            {
                using (var stream = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    byte[] data = Utf8.GetBytes(value);
                    stream.Write(data, 0, data.Length);
                    stream.Flush(true);
                }
                if (File.Exists(file))
                {
                    Plain(file);
                    File.Replace(tmp, file, null);
                }
                else File.Move(tmp, file);
            }
            finally { if (File.Exists(tmp)) File.Delete(tmp); }
        }
        public static void Writable(string path)
        {
            PlainParents(path);
            Directory.CreateDirectory(path);
            Plain(path);
            using (new FileStream(Path.Combine(path, "." + Id() + ".test"), FileMode.CreateNew,
                FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose)) {}
        }
    }

    internal sealed class Locale
    {
        readonly Bag fallback = Bag.Parse(Files.Asset("English"),true);
        Bag strings;
        public string Code { get; private set; }
        public Locale(string code) { Load(code); }
        public void Load(string code)
        {
            Code = code == "ru" ? "ru" : "en";
            try { strings = Bag.Read(Path.Combine(Files.Root, "Languages", Code + ".ini"), true); }
            catch { strings = Code == "ru" ? Bag.Parse(Files.Asset("Russian"),true) : fallback; }
        }
        public string T(string key, params object[] args)
        {
            string text = strings.Get(key, fallback.Get(key, key)).Replace(@"\n", "\n");
            if (args.Length == 0) return text;
            try { return string.Format(CultureInfo.CurrentCulture, text, args); }
            catch (FormatException) { return string.Format(CultureInfo.InvariantCulture, fallback.Get(key,key), args); }
        }
    }
}
