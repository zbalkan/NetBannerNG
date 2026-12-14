using System;
using System.IO;
using System.Linq;
using System.Xml;
using System.Xml.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NetBannerNG.Classification;

namespace NetBannerNG.Tests
{
    [TestClass]
    public class ClassificationCatalogTests
    {
        private static readonly string[] Locales = { "en-GB", "en-US", "tr-TR" };

        [TestMethod]
        [DataRow("UK", "UK TOP SECRET")]
        [DataRow("DE", "GEHEIM")]
        [DataRow("EE", "TÄIESTI SALAJANE")]
        [DataRow("TR", "ÇOK GİZLİ")]
        public void TextualPresets_UseNeutralColours(string profile, string label)
        {
            var catalog = ClassificationCatalogRegistry.Resolve(profile);
            Assert.AreEqual("#FFFFFF", catalog.ResolveBackgroundFromLabel(label, "unmatched"));
            Assert.AreEqual("#000000", catalog.ResolveForegroundFromLabel(label, "unmatched"));
        }

        [TestMethod]
        [DataRow("NATO", "NATO UNCLASSIFIED", "#007A33", "#FFFFFF")]
        [DataRow("NATO", "NATO SECRET", "#C8102E", "#FFFFFF")]
        [DataRow("US", "SECRET", "#C8102E", "#FFFFFF")]
        [DataRow("AU", "SECRET", "#FFA500", "#000000")]
        public void ExplicitColours_ArePreserved(string profile, string label, string background, string foreground)
        {
            var catalog = ClassificationCatalogRegistry.Resolve(profile);
            Assert.AreEqual(background, catalog.ResolveBackgroundFromLabel(label, "unmatched"));
            Assert.AreEqual(foreground, catalog.ResolveForegroundFromLabel(label, "unmatched"));
        }

        [TestMethod]
        public void CatalogResolution_AcceptsOnlyClassificationIdentity()
        {
            var catalog = ClassificationCatalogRegistry.Resolve("US");
            Assert.AreEqual("#C8102E", catalog.ResolveBackgroundFromLabel("SECRET", "unmatched"));
            Assert.AreEqual("unmatched", catalog.ResolveBackgroundFromLabel("SECRET | TOP SECRET", "unmatched"));
        }

        [TestMethod]
        public void EveryPolicySelection_MatchesRuntimeCatalogAndLocalisations()
        {
            var path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "GPO");
            using var reader = XmlReader.Create(Path.Combine(path, "NetBannerNG.admx"), new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
            var document = XDocument.Load(reader);
            var ns = document.Root!.Name.Namespace;
            var selections = document.Descendants(ns + "item")
                .Where(item => ((string?)item.Attribute("displayName"))?.StartsWith("$(string.ng_class_sel_", StringComparison.Ordinal) == true)
                .ToArray();
            Assert.IsTrue(selections.Length > 0);
            foreach (var item in selections)
            {
                var value = item.Element(ns + "value")!.Element(ns + "string")!.Value;
                var separator = value.IndexOf(" - ", StringComparison.Ordinal);
                Assert.IsTrue(separator > 0, value);
                var catalog = ClassificationCatalogRegistry.Resolve(value.Substring(0, separator));
                var label = value.Substring(separator + 3);
                Assert.AreNotEqual("unmatched", catalog.ResolveBackgroundFromLabel(label, "unmatched"), value);
            }
            foreach (var locale in Locales)
            {
                using var localeReader = XmlReader.Create(Path.Combine(path, locale, "NetBannerNG.adml"), new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
                var resource = XDocument.Load(localeReader);
                var strings = resource.Descendants(resource.Root!.Name.Namespace + "string")
                    .ToDictionary(element => (string)element.Attribute("id")!, element => element.Value, StringComparer.Ordinal);
                foreach (var item in selections)
                {
                    var reference = (string)item.Attribute("displayName")!;
                    var id = reference.Substring(9, reference.Length - 10);
                    Assert.IsTrue(strings.ContainsKey(id), locale + ": " + id);
                    Assert.AreEqual(item.Element(ns + "value")!.Element(ns + "string")!.Value, strings[id], locale + ": " + id);
                }
            }
        }
    }
}
