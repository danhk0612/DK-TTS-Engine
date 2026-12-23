using System.Text.Json;

sealed class BudgetException(string message,bool exceeded=false) : IOException(message)
{
    internal bool Exceeded { get; }=exceeded;
}

// Shared by installations running as the same Windows user. Count attempted
// characters, not vendor credits. A canceled send may already have been billed.
sealed record ElevenBudget(DateOnly Date,long Day,long Month)
{
    const string FileName="eleven-attempts.json";
    static readonly JsonSerializerOptions Json=new() { AllowDuplicateProperties=false,
        RespectRequiredConstructorParameters=true };

    internal static ElevenBudget Read(string root,DateOnly today)
    {
        try
        {
            using var file=new FileStream(Path.Combine(root,FileName),FileMode.Open,FileAccess.Read,FileShare.Read|FileShare.Delete);
            var prior=JsonSerializer.Deserialize<ElevenBudget>(file,Json);
            if (prior==null || prior.Day<0 || prior.Month<prior.Day || prior.Date>today || prior.Date==default)
                throw new JsonException();
            if (prior.Date==today) return prior;
            return new(today,0,prior.Date.Year==today.Year && prior.Date.Month==today.Month ? prior.Month : 0);
        }
        catch (FileNotFoundException) { return new(today,0,0); }
        catch (DirectoryNotFoundException) { return new(today,0,0); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            throw new BudgetException("전송량 기록과 PC 날짜를 확인하세요. 요청을 보내지 않았습니다.");
        }
    }

    internal static (int Day,int Month) Limits(string root,ElevenOptions draft,string? openAiRoot=null)
    {
        static int Stricter(int a,int b) => a==0 || b==0 ? Math.Max(a,b) : Math.Min(a,b);
        var saved=openAiRoot==null ? Preferences.SavedLimits(root) : Preferences.HttpSettings(openAiRoot).OpenAi;
        return (Stricter(saved.DayLimit,draft.DayLimit),Stricter(saved.MonthLimit,draft.MonthLimit));
    }

    internal static void Reserve(string root,ElevenOptions options,int count,CancellationToken token,DateOnly? date=null,string? openAiRoot=null)
    {
        if (count is < 1 or > 100) throw new ArgumentOutOfRangeException(nameof(count));
        options.Validate(openAiRoot!=null);
        try
        {
            Preferences.Exclusive(()=>{
                token.ThrowIfCancellationRequested();
                var usage=Read(root,date ?? DateOnly.FromDateTime(DateTime.Now));
                var limits=Limits(root,options,openAiRoot);
                if (limits.Day>0 && usage.Day>limits.Day-count)
                    throw new BudgetException("하루 전송 한도를 초과합니다. 한도를 늘리려면 먼저 설정을 저장하세요.",true);
                if (limits.Month>0 && usage.Month>limits.Month-count)
                    throw new BudgetException("월간 전송 한도를 초과합니다. 한도를 늘리려면 먼저 설정을 저장하세요.",true);
                var next=new ElevenBudget(usage.Date,checked(usage.Day+count),checked(usage.Month+count));
                Directory.CreateDirectory(root);
                string temp=Path.Combine(root,$"eleven-{Guid.NewGuid():N}.tmp");
                try
                {
                    File.WriteAllBytes(temp,JsonSerializer.SerializeToUtf8Bytes(next,Json));
                    token.ThrowIfCancellationRequested();
                    File.Move(temp,Path.Combine(root,FileName),true);
                }
                finally { File.Delete(temp); }
            });
        }
        catch (BudgetException) { throw; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or OverflowException)
        {
            throw new BudgetException("전송량을 기록할 수 없어 요청을 보내지 않았습니다.");
        }
    }
}
