using QqAiAssistant.App.Services.Attachments;
using QqAiAssistant.OneBotGateway;

namespace QqAiAssistant.App.Services;

/// <summary>Closed, user-readable reasons. Never display upstream exception text or download credentials.</summary>
internal static class QqAttachmentFailures
{
    internal static AttachmentReadException Source(OneBotGatewayException failure) => Create(failure.Failure switch
    {
        OneBotGatewayFailure.IdentityMismatch => "source_changed",
        OneBotGatewayFailure.Timeout => "qq_source_timeout",
        OneBotGatewayFailure.Transport => "qq_source_transport",
        OneBotGatewayFailure.HttpRejected or OneBotGatewayFailure.ApiRejected => "qq_source_rejected",
        OneBotGatewayFailure.InvalidShape or OneBotGatewayFailure.InvalidMessage or
            OneBotGatewayFailure.InvalidJson or OneBotGatewayFailure.UnsupportedOperation => "qq_source_invalid_reference",
        OneBotGatewayFailure.PayloadTooLarge => "qq_source_too_large",
        _ => "qq_attachment_unavailable"
    });

    internal static AttachmentReadException Create(string code) => new(code,
        Explain(code) ?? "QQ 附件暂不可用，请重试。");

    internal static string? Explain(string code) => code switch
    {
        "qq_not_connected" => "QQ 尚未连接，请先连接后重试。已有本机解析内容仍可读取。",
        "qq_source_rejected" => "QQ 拒绝了这次附件请求；尚不能判断附件是否过期。请确认 QQ 已连接后重试。",
        "qq_source_invalid_reference" => "QQ 未返回可用的附件引用，请重新同步这条来源消息后重试。",
        "qq_source_too_large" => "QQ 返回的附件信息过大，未继续读取；可在 QQ 中保存原件后从本机添加。",
        "qq_source_timeout" => "向 QQ 获取附件地址超时，请重试。",
        "qq_source_transport" => "与本机 QQ 收件通道的连接中断，请连接 QQ 后重试。",
        "qq_download_address_rejected" => "QQ 未提供可验证的下载地址；未读取本地缓存路径或未知站点。可在 QQ 中保存原件后从本机添加。",
        "qq_download_rejected" => "附件下载被服务器拒绝，链接可能已失效或暂不可用。请重试获取。",
        "qq_download_timeout" => "下载 QQ 附件超时，请重试。",
        "qq_download_transport" => "QQ 附件下载连接中断，请重试。",
        "qq_image_invalid" => "图片已下载，但未能解析成可显示的画面。可在 QQ 中检查原图后重试。",
        "source_changed" => "QQ 当前返回的附件与已保存消息不一致；没有读取其他附件，请重新核对来源。",
        "file_size" => "文件为空或过大，请选择不超过 100 MiB 的附件。",
        _ => null
    };
}
