using System;
using System.IO;
using System.Linq;
using System.Xml;
using System.Xml.Linq;

namespace RadarTray
{
    internal sealed class RadarSettings
    {
        private readonly string path;
        private readonly string[][] selections = new string[2][];
        internal Family Family;

        internal RadarSettings(string directory)
        {
            path = Path.Combine(directory, "settings.xml");
            try
            {
                using (var reader = XmlReader.Create(path, new XmlReaderSettings
                {
                    DtdProcessing = DtdProcessing.Prohibit,
                    XmlResolver = null,
                    MaxCharactersInDocument = 65536
                }))
                {
                    var root = XDocument.Load(reader).Root;
                    if (root == null || root.Name != "radar") return;
                    Family = (string)root.Attribute("family") == "GPT" ? Family.Gpt : Family.Gemini;
                    foreach (var group in root.Elements("selection"))
                    {
                        var family = (string)group.Attribute("family");
                        if (family != "Gemini" && family != "GPT") continue;
                        selections[family == "GPT" ? 1 : 0] = group.Elements("model").Select(x => x.Value)
                            .Where(x => !String.IsNullOrWhiteSpace(x)).Distinct(StringComparer.Ordinal).ToArray();
                    }
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            catch (XmlException) { }
        }

        internal string[] GetSelection(Family family)
        {
            return selections[(int)family];
        }

        internal void SetSelection(Family family, string[] models)
        {
            selections[(int)family] = models;
        }

        internal bool Save()
        {
            string staging = path + ".new";
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                var root = new XElement("radar", new XAttribute("family", Family == Family.Gpt ? "GPT" : "Gemini"));
                for (int index = 0; index < selections.Length; index++)
                {
                    if (selections[index] == null) continue;
                    root.Add(new XElement("selection", new XAttribute("family", index == 0 ? "Gemini" : "GPT"),
                        selections[index].Select(name => new XElement("model", name))));
                }
                root.Save(staging);
                if (File.Exists(path)) File.Replace(staging, path, null);
                else File.Move(staging, path);
                return true;
            }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
            finally
            {
                try { File.Delete(staging); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }
}
