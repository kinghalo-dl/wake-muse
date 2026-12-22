namespace WakeMuse.Core;

/// <summary>
/// 初回読み込みだけが Unknown / timed out の白画面になり、手で
/// 再読み込みすると数秒で戻る、という一過性の失敗への手当て。
/// 2026-12-19 の実機で、起動直後のホームが timed out で止まり
/// F5 で直った。通話経路には専用チャットの読み直しがあるのに、
/// ホームには無かった。実証済みの形をそのまま持ってくる。
///
/// プロファイルは消さず、同じ WebView2 を Reload するだけなので
/// ログイン状態はそのまま残る。回数には上限を置き、間隔を広げる。
/// 認証エラー等（4xx）を叩き続けても直らないので対象にしない。
/// WPF にも WebView2 にも依存させないのは、アプリを起動せずに
/// 単体で確かめるため。
/// </summary>
public sealed class WebReloadPolicy
{
    public const int MaxAttempts = 3;
    static readonly TimeSpan[] Delays =
    {
        TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10),
    };

    public int Attempts { get; private set; }

    public void Reset() => Attempts = 0;

    /// <summary>
    /// 失敗を1件受け、再読み込みするなら待ち時間を返す。
    /// 通話中・通話開始中は呼ばれた側が callBusy で止める（ここでも
    /// 回数を消費しない。通話が終わった後の失敗から数え直せるように）。
    /// </summary>
    public TimeSpan? OnFailure(int httpStatusCode, bool callBusy)
    {
        if (callBusy) return null;
        var transient = httpStatusCode == 0 || httpStatusCode == 408
                        || httpStatusCode == 429 || httpStatusCode >= 500;
        if (!transient || Attempts >= MaxAttempts) return null;
        return Delays[Attempts++];
    }

    /// <summary>
    /// ログ用の URL。chat_id の入った URL はこのアプリ自身のログなので
    /// そのまま残すが、資格情報やトークンが混ざるクエリは伏せる。
    /// ID らしい値（UUID）だけ素通しし、他は名前だけ残す。
    /// </summary>
    public static string RedactUrl(string? url)
    {
        if (string.IsNullOrEmpty(url)) return "(none)";
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u))
            return url.Split('?', '#')[0];
        var text = u.Scheme + "://" + u.Host + (u.IsDefaultPort ? "" : ":" + u.Port) + u.AbsolutePath;
        if (u.Query.Length > 1)
        {
            var parts = u.Query[1..].Split('&', StringSplitOptions.RemoveEmptyEntries).Select(pair =>
            {
                var i = pair.IndexOf('=');
                if (i < 0) return pair;
                var value = Uri.UnescapeDataString(pair[(i + 1)..]);
                return Guid.TryParse(value, out _) ? pair : pair[..i] + "=*";
            });
            text += "?" + string.Join("&", parts);
        }
        return text;   // フラグメントは落とす（トークンが居ることがある）
    }
}
