using System.Xml.Linq;

namespace QqAiAssistant.App.Tests.Presentation;

internal static class WpfFixtureMarkup
{
    internal static void LinkApplicationControls(XElement markup)
    {
        // Compiled app markup resolves its own CLR namespace. Loose XAML loaded
        // from the test assembly needs the original assembly named explicitly.
        const string localNamespace = "clr-namespace:QqAiAssistant.App.Presentation";
        XNamespace linkedNamespace = localNamespace + ";assembly=QqAiAssistant.App";
        markup.SetAttributeValue(XNamespace.Xmlns + "appPresentation", linkedNamespace.NamespaceName);
        foreach (var element in markup.DescendantsAndSelf().Where(item => item.Name.NamespaceName == localNamespace))
            element.Name = linkedNamespace + element.Name.LocalName;
        foreach (var attribute in markup.DescendantsAndSelf().Attributes()
                     .Where(item => item.Name.NamespaceName == localNamespace).ToArray())
        {
            attribute.Parent!.SetAttributeValue(linkedNamespace + attribute.Name.LocalName, attribute.Value);
            attribute.Remove();
        }
    }
}
