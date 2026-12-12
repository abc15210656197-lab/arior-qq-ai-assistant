using System.ComponentModel;
using QqAiAssistant.App.Services.AcademicWorkflow;
using Row = QqAiAssistant.App.Presentation.AcademicDrawer.AcademicDrawerRow;

namespace QqAiAssistant.CardLab;

// Compare a proposed end state in the same XAML without changing the saved item, the live
// status calculation or participation. A date alone is never proof of an exact end time.
internal sealed class EndedPreview(Row original, DateTimeOffset last) : CustomTypeDescriptor, INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged
    {
        add => original.PropertyChanged += value;
        remove => original.PropertyChanged -= value;
    }

    internal Row Original => original;
    public string CardEventDateLabel => "活动已结束";
    public string CardEventSubLabel => last.ToString("MM-dd HH:mm 结束");
    public bool HasCardEventSubLabel => true;
    public bool AsksParticipation => false;

    internal static object Project(Row row, DateTimeOffset now)
    {
        var item = row.Item.Value;
        DateTimeOffset? end = null;
        if (item.Registration?.GetSessions() is { Count: > 0 } slots && slots.All(s => s.EndTime.HasValue))
            end = slots.Max(s => new DateTimeOffset(s.Date, s.EndTime!.Value, now.Offset));
        else if (item.Registration is null && item.Kind == AcademicItemKind.Event &&
            item.Date is { } day && item.EndTime is { } until)
            end = new DateTimeOffset(day, until, now.Offset);
        return end.HasValue && now >= end ? new EndedPreview(row, end.Value) : row;
    }

    public override PropertyDescriptorCollection GetProperties() => GetProperties(null);

    public override PropertyDescriptorCollection GetProperties(Attribute[]? attributes)
    {
        var changes = TypeDescriptor.GetProperties(typeof(EndedPreview));
        return new PropertyDescriptorCollection(TypeDescriptor.GetProperties(original).Cast<PropertyDescriptor>()
            .Select(p => changes[p.Name] ?? p).ToArray(), true);
    }

    public override object GetPropertyOwner(PropertyDescriptor? property) =>
        property?.ComponentType == typeof(EndedPreview) ? this : original;
}
