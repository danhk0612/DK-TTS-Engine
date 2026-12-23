using System.Text.Json;

internal static class ElevenUsage
{
    // This endpoint reports character counts. Credit pricing depends on the model.
    internal static async Task<string> QueryAsync(HttpClient client,string key,CancellationToken token)
    {
        if (!ServiceKeyStore.IsValid(key)) throw new InvalidDataException();
        token.ThrowIfCancellationRequested();
        using var request=new HttpRequestMessage(HttpMethod.Get,"https://api.elevenlabs.io/v1/user/subscription");
        request.Headers.Add("xi-api-key",key);
        using var response=await client.SendAsync(request,token).ConfigureAwait(false);
        if (response.StatusCode!=System.Net.HttpStatusCode.OK)
            throw new HttpRequestException("구독 조회 실패",null,response.StatusCode);
        var bytes=await response.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false);
        try
        {
            using var doc=JsonDocument.Parse(bytes,new JsonDocumentOptions { AllowDuplicateProperties=false });
            var root=doc.RootElement;
            long Count(string field)
            {
                if (root.ValueKind!=JsonValueKind.Object || !root.TryGetProperty(field,out var n) ||
                    n.ValueKind!=JsonValueKind.Number || !n.TryGetInt64(out long count) || count<0)
                    throw new JsonException();
                return count;
            }
            long used=Count("character_count"),limit=Count("character_limit");
            string balance=used>limit ? FormattableString.Invariant($"기본 한도 초과 {used-limit:N0}자")
                : FormattableString.Invariant($"기본 잔여 {limit-used:N0}자");
            return FormattableString.Invariant($"구독 사용 {used:N0}자 · {balance} · 크레딧 별도 확인");
        }
        catch (JsonException) { throw new JsonException("구독 사용량을 확인할 수 없습니다."); }
    }
}
