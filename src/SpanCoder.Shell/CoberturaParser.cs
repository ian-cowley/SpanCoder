using System;
using System.Collections.Generic;

namespace SpanCoder.Shell
{
    public static class CoberturaParser
    {
        private const long MaxCoverageXmlChars = 64_000_000;

        public static Dictionary<string, Dictionary<int, bool>> Parse(string xmlContent, string? workspaceRootPath = null)
        {
            var coverageData = new Dictionary<string, Dictionary<int, bool>>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrEmpty(xmlContent)) return coverageData;

            var settings = new System.Xml.XmlReaderSettings
            {
                DtdProcessing = System.Xml.DtdProcessing.Prohibit,
                XmlResolver = null,
                MaxCharactersInDocument = MaxCoverageXmlChars
            };
            using var stringReader = new System.IO.StringReader(xmlContent);
            using var xmlReader = System.Xml.XmlReader.Create(stringReader, settings);
            var doc = System.Xml.Linq.XDocument.Load(xmlReader);

            string? canonicalRoot = null;
            if (!string.IsNullOrWhiteSpace(workspaceRootPath))
            {
                canonicalRoot = System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(workspaceRootPath));
            }
            var pathCmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

            foreach (var classEl in doc.Descendants("class"))
            {
                string filename = classEl.Attribute("filename")?.Value ?? "";
                if (string.IsNullOrEmpty(filename)) continue;

                string fullPath = filename;
                if (!System.IO.Path.IsPathRooted(fullPath) && canonicalRoot != null)
                {
                    fullPath = System.IO.Path.GetFullPath(System.IO.Path.Combine(canonicalRoot, filename));
                }
                else if (canonicalRoot != null)
                {
                    fullPath = System.IO.Path.GetFullPath(fullPath);
                }

                if (canonicalRoot != null &&
                    !fullPath.StartsWith(canonicalRoot + System.IO.Path.DirectorySeparatorChar, pathCmp) &&
                    !string.Equals(fullPath, canonicalRoot, pathCmp))
                {
                    continue;
                }

                if (!coverageData.TryGetValue(fullPath, out var lineCoverage))
                {
                    lineCoverage = new Dictionary<int, bool>();
                    coverageData[fullPath] = lineCoverage;
                }

                foreach (var lineEl in classEl.Descendants("line"))
                {
                    if (!int.TryParse(lineEl.Attribute("number")?.Value, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int lineNum) || lineNum <= 0)
                        continue;
                    if (!int.TryParse(lineEl.Attribute("hits")?.Value, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int hits))
                        continue;

                    bool isCovered = hits > 0;
                    if (lineCoverage.TryGetValue(lineNum, out bool existing))
                    {
                        lineCoverage[lineNum] = existing || isCovered;
                    }
                    else
                    {
                        lineCoverage[lineNum] = isCovered;
                    }
                }
            }

            return coverageData;
        }

        public static Dictionary<string, Dictionary<int, bool>> ParseFile(string xmlPath, string? workspaceRootPath = null)
        {
            var coverageData = new Dictionary<string, Dictionary<int, bool>>(StringComparer.OrdinalIgnoreCase);
            if (!System.IO.File.Exists(xmlPath)) return coverageData;
            return Parse(System.IO.File.ReadAllText(xmlPath), workspaceRootPath);
        }
    }
}
