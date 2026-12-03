using BlueArchiveAPI.Services;
using Schale.Data;
using Schale.MX.NetworkProtocol;
using Schale_Server.Core;

namespace Schale_Server.Core.NetworkProtocol.Handlers;

public class ContentLogHandler : ProtocolHandlerBase
{
    private readonly ISessionKeyService _sessionService;

    public ContentLogHandler(
        IProtocolHandlerRegistry registry,
        ISessionKeyService sessionService) : base(registry)
    {
        _sessionService = sessionService;
    }

    // telemetry sink; nothing to keep.
    [ProtocolHandler(Protocol.ContentLog_UIOpenStatistics)]
    public async Task<ContentLogUIOpenStatisticsResponse> UIOpenStatistics(
        SchaleDataContext db,
        ContentLogUIOpenStatisticsRequest request,
        ContentLogUIOpenStatisticsResponse response)
    {
        await _sessionService.GetAuthenticatedUser(db, request.SessionKey);
        return response;
    }

    // telemetry sink for lobby/event banner clicks; returning an error here kicks the client back to the title screen.
    [ProtocolHandler(Protocol.ContentLog_BannerClickLog)]
    public async Task<ContentLogBannerClickLogResponse> BannerClickLog(
        SchaleDataContext db,
        ContentLogBannerClickLogRequest request,
        ContentLogBannerClickLogResponse response)
    {
        await _sessionService.GetAuthenticatedUser(db, request.SessionKey);
        return response;
    }
}
