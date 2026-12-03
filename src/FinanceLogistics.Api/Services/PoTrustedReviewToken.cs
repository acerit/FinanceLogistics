using System.Security.Cryptography;
using System.Text.Json;
using FinanceLogistics.Application.Imports;
using Microsoft.AspNetCore.DataProtection;

namespace FinanceLogistics.Api.Services;

public sealed record PoReviewTicket(long ActorId,Guid SessionId,long BatchId,string Digest,DateTimeOffset ExpiresAtUtc);
public sealed class PoTrustedReviewToken(IDataProtectionProvider provider,TimeProvider clock)
{
    private readonly IDataProtector protector=provider.CreateProtector("FinanceLogistics.PO.ControlledReview.TEST.V1");
    private static PoImportFault Invalid()=>new(409,"PO_RELEASE_REVIEW_INVALID","Refresh the Finance review before confirming.");
    public (string Token,PoReviewTicket Ticket) Issue(long actorId,Guid sessionId,long batchId,string digest)
    {
        if(actorId<=0||sessionId==Guid.Empty||batchId<=0||digest.Length!=64||!digest.All(Uri.IsHexDigit)) throw Invalid();
        var ticket=new PoReviewTicket(actorId,sessionId,batchId,digest,clock.GetUtcNow().AddMinutes(15));
        return (protector.Protect(JsonSerializer.Serialize(ticket)),ticket);
    }
    public PoReviewTicket Read(string? token,long actorId,Guid sessionId,long batchId)
    {
        if(string.IsNullOrWhiteSpace(token)||token.Length>8192||actorId<=0||sessionId==Guid.Empty||batchId<=0) throw Invalid();
        PoReviewTicket ticket;
        try {ticket=JsonSerializer.Deserialize<PoReviewTicket>(protector.Unprotect(token))??throw Invalid();}
        catch(Exception e) when(e is CryptographicException or FormatException or JsonException or ArgumentException){throw Invalid();}
        if(ticket.ActorId!=actorId||ticket.SessionId!=sessionId||ticket.BatchId!=batchId||ticket.Digest is not {Length:64}||!ticket.Digest.All(Uri.IsHexDigit)) throw Invalid();
        if(clock.GetUtcNow()>=ticket.ExpiresAtUtc) throw new PoImportFault(409,"PO_RELEASE_REVIEW_EXPIRED","Review expired. Refresh the Finance review.");
        return ticket;
    }
}
