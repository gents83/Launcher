using System.Collections.Generic;
using System.Xml;
using System.Xml.Linq;

namespace Launcher.App.Settings;

internal static class TeaBoxConnectionSettingsXmlReader
{
    internal static XDocument ReadWithoutPasswordValues(XmlReader reader)
    {
        ArgumentNullException.ThrowIfNull(reader);

        var document = new XDocument();
        var elementStack = new Stack<XElement>();
        var skippedDepth = 0;
        while (reader.Read())
        {
            if (skippedDepth > 0)
            {
                if (reader.NodeType == XmlNodeType.Element && !reader.IsEmptyElement)
                    skippedDepth++;
                else if (reader.NodeType == XmlNodeType.EndElement)
                    skippedDepth--;
                continue;
            }

            switch (reader.NodeType)
            {
                case XmlNodeType.Element:
                    if (IsPasswordValueElement(reader))
                    {
                        if (!reader.IsEmptyElement)
                            skippedDepth = 1;
                        continue;
                    }

                    var element = new XElement(XName.Get(reader.LocalName, reader.NamespaceURI));
                    CopyNonPasswordAttributes(reader, element);
                    if (elementStack.Count == 0)
                        document.Add(element);
                    else
                        elementStack.Peek().Add(element);

                    if (!reader.IsEmptyElement)
                        elementStack.Push(element);
                    break;

                case XmlNodeType.EndElement:
                    if (elementStack.Count > 0)
                        elementStack.Pop();
                    break;

                case XmlNodeType.Text:
                case XmlNodeType.CDATA:
                case XmlNodeType.Whitespace:
                case XmlNodeType.SignificantWhitespace:
                    if (elementStack.Count > 0)
                        elementStack.Peek().Add(new XText(reader.Value));
                    break;
            }
        }

        return document;
    }

    private static bool IsPasswordValueElement(XmlReader reader)
    {
        if (reader.LocalName.Contains("Password", StringComparison.OrdinalIgnoreCase))
            return true;

        return reader.LocalName.Equals("Property", StringComparison.OrdinalIgnoreCase)
            && HasPasswordNamedAttribute(reader);
    }

    private static void CopyNonPasswordAttributes(XmlReader reader, XElement element)
    {
        if (!reader.MoveToFirstAttribute())
            return;

        do
        {
            if (reader.Prefix == "xmlns"
                || reader.Name.Equals("xmlns", StringComparison.Ordinal)
                || reader.LocalName.Contains("Password", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            element.Add(new XAttribute(XName.Get(reader.LocalName, reader.NamespaceURI), reader.Value));
        }
        while (reader.MoveToNextAttribute());

        reader.MoveToElement();
    }

    private static bool HasPasswordNamedAttribute(XmlReader reader)
    {
        for (var index = 0; index < reader.AttributeCount; index++)
        {
            reader.MoveToAttribute(index);
            if (reader.LocalName.Equals("name", StringComparison.OrdinalIgnoreCase)
                && reader.Value.Contains("Password", StringComparison.OrdinalIgnoreCase))
            {
                reader.MoveToElement();
                return true;
            }
        }

        reader.MoveToElement();
        return false;
    }
}
