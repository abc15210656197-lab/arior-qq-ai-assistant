namespace QqAiAssistant.App.Services.AcademicWorkflow;

public sealed partial class AcademicNoticeExtractor
{
    // For an image-only message, Text comes from local OCR. The model may have used the separately
    // supplied image. Neither an OCR miss nor the availability of that image authenticates its quote.
    private static string AnchorQuoteReviewReason(AcademicNotice notice) => notice.IsImageText
        ? "模型引述与本机识别的图片文字未能对应，请打开 QQ 原消息查看图片。"
        : notice.IsFileText && notice.VisualImages.Count > 0
            ? "模型引述与本机读取的文件文字未能对应，请打开 QQ 原消息查看文件。"
        : "模型所引文字与这条通知不符，请对照实际原文确认。";
}
