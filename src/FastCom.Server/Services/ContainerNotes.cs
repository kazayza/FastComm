namespace FastCom.Server.Services;

/// <summary>
/// ‏#108 — أرقام الحاويات اليدوية: تُخزَّن داخل عمود <c>Notes</c> القائم نفسه
/// (بلا أي تغيير في قاعدة البيانات) ككتلة ختامية: سطر عنوانه بالضبط
/// «أرقام الحاويات:» يتبعه رقم حاوية واحد في كل سطر حتى نهاية النص.
///
/// <para>
/// ‏#109 — ملاحظات **فاتورة المورد** قد تحمل كتلة ختامية ثانية بعد كتلة
/// الحاويات مباشرة: ختم التحويل لفاتورة عميل — سطر عنوانه بالضبط
/// «حُوّلت إلى فاتورة عميل:» يتبعه سطر برقم فاتورة العميل ثم سطر
/// «بتاريخ yyyy-MM-dd». الترتيب ثابت: الحاويات أولًا ثم الختم، وكل كتلة
/// تُفصل وتُدمج مستقلة مع حفظ الأخرى كما هي.
/// </para>
///
/// <para>
/// الفصل والدمج يحدثان هنا فقط على الخادم — العميل يستلم الملاحظات نظيفة
/// والحاويات والختم في حقول مستقلة، ولا يرى الكتل الخام أبدًا داخل الملاحظات.
/// </para>
///
/// <para>
/// 🔴 ملاحظات بلا أي سطر عنوان تمر كما هي حرفيًا (دخولًا وخروجًا) — لا قصّ ولا تعديل.
/// </para>
/// </summary>
public static class ContainerNotes
{
    /// <summary>سطر العنوان الذي يفتتح كتلة الحاويات داخل الملاحظات.</summary>
    public const string Marker = "أرقام الحاويات:";

    /// <summary>‏#109 — سطر العنوان الذي يفتتح كتلة ختم التحويل داخل ملاحظات فاتورة المورد.</summary>
    public const string StampMarker = "حُوّلت إلى فاتورة عميل:";

    /// <summary>حد عمود الملاحظات في القاعدة (StringLength 1000).</summary>
    public const int MaxLength = 1000;

    /// <summary>‏#109 — ختم تحويل فاتورة مورد إلى فاتورة عميل (رقم الفاتورة + تاريخ التحويل).</summary>
    public record ConversionStamp(string InvoiceNumber, string Date);

    /// <summary>نتيجة الفصل الكامل: ملاحظات نظيفة + نص الحاويات + ختم التحويل.</summary>
    public record Parts(string? CleanNotes, string? ContainersText, ConversionStamp? Stamp);

    /// <summary>
    /// يفصل الملاحظات المخزّنة إلى (ملاحظات نظيفة، نص الحاويات).
    /// بلا سطر عنوان: الملاحظات تعود كما هي دون أي تغيير والحاويات <c>null</c>.
    /// </summary>
    public static (string? CleanNotes, string? ContainersText) Extract(string? notes)
    {
        var p = ExtractAll(notes);
        return (p.CleanNotes, p.ContainersText);
    }

    /// <summary>
    /// ‏#109 — الفصل الكامل: (ملاحظات نظيفة، نص الحاويات، ختم التحويل).
    /// الكتلتان ختاميتان بأي ترتيب وُجدتا؛ كل كتلة تُقرأ حتى بداية الكتلة
    /// التالية أو نهاية النص. بلا أي عنوان: الملاحظات تعود كما هي حرفيًا.
    /// </summary>
    public static Parts ExtractAll(string? notes)
    {
        if (string.IsNullOrEmpty(notes)) return new Parts(notes, null, null);

        var lines = notes.Split('\n');

        var cIdx = -1;
        var sIdx = -1;
        for (var idx = 0; idx < lines.Length; idx++)
        {
            var t = lines[idx].Trim();
            if (cIdx < 0 && t == Marker) cIdx = idx;
            if (sIdx < 0 && t == StampMarker) sIdx = idx;
        }

        if (cIdx < 0 && sIdx < 0) return new Parts(notes, null, null);

        var firstBlock = Math.Min(cIdx < 0 ? int.MaxValue : cIdx,
                                  sIdx < 0 ? int.MaxValue : sIdx);
        var clean = string.Join("\n", lines.Take(firstBlock)).TrimEnd();

        string? BlockContent(int markerIdx, int otherIdx)
        {
            if (markerIdx < 0) return null;
            var end = otherIdx > markerIdx ? otherIdx : lines.Length;
            var text = string.Join("\n", lines.Skip(markerIdx + 1).Take(end - markerIdx - 1)).Trim();
            return text.Length == 0 ? null : text;
        }

        var containers = BlockContent(cIdx, sIdx);

        ConversionStamp? stamp = null;
        var stampText = BlockContent(sIdx, cIdx);
        if (stampText is not null)
        {
            var sLines = stampText.Split('\n')
                .Select(x => x.Trim()).Where(x => x.Length > 0).ToList();
            if (sLines.Count > 0)
            {
                var date = sLines.Count > 1 && sLines[1].StartsWith("بتاريخ ")
                    ? sLines[1]["بتاريخ ".Length..].Trim()
                    : "";
                stamp = new ConversionStamp(sLines[0], date);
            }
        }

        return new Parts(clean.Length == 0 ? null : clean, containers, stamp);
    }

    /// <summary>
    /// يدمج الملاحظات النظيفة ونص الحاويات في نص واحد جاهز للتخزين.
    /// نص الحاويات يُطبَّع أولًا (تقسيم على الأسطر والفواصل، قصّ كل رقم،
    /// إسقاط الفراغات، وإعادة وصل بسطر لكل رقم). إن خلا من أي رقم يعود
    /// نص الملاحظات كما هو (و<c>null</c> إن خلا الاثنان).
    /// 🔴 على المستدعي رفض الحفظ إن تجاوز الناتج <see cref="MaxLength"/>.
    /// </summary>
    public static string? Compose(string? cleanNotes, string? containersText) =>
        Compose(cleanNotes, containersText, null);

    /// <summary>
    /// ‏#109 — الدمج الكامل لملاحظات فاتورة المورد: ملاحظات نظيفة + كتلة
    /// الحاويات + كتلة ختم التحويل (بهذا الترتيب الثابت). تمرير ختم
    /// <c>null</c> يحذف كتلة الختم؛ وتمرير نص حاويات خالٍ يحذف كتلة الحاويات.
    /// </summary>
    public static string? Compose(string? cleanNotes, string? containersText,
        ConversionStamp? stamp)
    {
        var result = (string?)null;

        var numbers = SplitNumbers(containersText);
        var clean = string.IsNullOrWhiteSpace(cleanNotes) ? null : cleanNotes.TrimEnd();
        result = clean;

        if (numbers.Count > 0)
        {
            var block = Marker + "\n" + string.Join("\n", numbers);
            result = result is null ? block : result + "\n" + block;
        }

        if (stamp is not null && !string.IsNullOrWhiteSpace(stamp.InvoiceNumber))
        {
            var block = StampMarker + "\n" + stamp.InvoiceNumber.Trim()
                        + "\n" + "بتاريخ " + stamp.Date;
            result = result is null ? block : result + "\n" + block;
        }

        return result;
    }

    /// <summary>يحوّل نص حاويات حر (أسطر و/أو فواصل) إلى قائمة أرقام نظيفة.</summary>
    public static List<string> SplitNumbers(string? containersText)
    {
        if (string.IsNullOrWhiteSpace(containersText)) return new List<string>();

        return containersText
            .Split(new[] { '\n', ',' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(x => x.Trim())
            .Where(x => x.Length > 0)
            .ToList();
    }
}
