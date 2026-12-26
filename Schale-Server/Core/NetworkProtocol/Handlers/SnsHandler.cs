using BlueArchiveAPI.Services;
using Schale.Data;
using Schale.MX.NetworkProtocol;
using Schale_Server.Services;

namespace Schale_Server.Core.NetworkProtocol.Handlers;

public class SnsHandler : ProtocolHandlerBase
{
    private readonly ISessionKeyService _sessionService;
    private readonly SnsPostService _posts;

    public SnsHandler(IProtocolHandlerRegistry registry, ISessionKeyService sessionService, SnsPostService posts) : base(registry)
    {
        _sessionService = sessionService;
        _posts = posts;
    }

    [ProtocolHandler(Protocol.SNS_PostRead)]
    public async Task<SNSPostReadResponse> PostRead(SchaleDataContext db, SNSPostReadRequest request, SNSPostReadResponse response)
    {
        var account = await _sessionService.GetAuthenticatedUser(db, request.SessionKey);
        response.SNSPostDBs = await _posts.MarkRead(db, account, request.SNSId);
        return response;
    }
}
