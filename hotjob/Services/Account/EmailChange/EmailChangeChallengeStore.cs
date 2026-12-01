using System.Security.Cryptography;
using System.Text;

namespace hotjob.Services.Account.EmailChange;

// Process-local only. Every operation, including limits, is serialized under sync.
public sealed class EmailChangeChallengeStore(TimeProvider clock, int maximumEntries = 10_000)
{
    public sealed record Issued(string Id, string Code, DateTimeOffset ExpiresAt);
    public sealed record ClaimData(string Id, string CurrentEmail, string Email, string NormalizedEmail, string SecurityStamp);
    private sealed class Window
    {
        public DateTimeOffset Until;
        public int Count;
    }
    private sealed class Account
    {
        public readonly Window Password = new();
        public readonly Window Delivery = new();
        public readonly Window Verification = new();
        public DateTimeOffset ResendAfter;
        public Challenge? Challenge;
    }
    private sealed class Challenge
    {
        public required ClaimData Data;
        public required byte[] Digest;
        public DateTimeOffset Expires;
        public int Failures;
        public bool Active;
        public bool Claimed;
    }

    private readonly object sync = new();
    private readonly Dictionary<string, Account> accounts = new(StringComparer.Ordinal);
    private readonly byte[] key = RandomNumberGenerator.GetBytes(32);

    public bool ChargePassword(string userId) => Charge(userId, a => a.Password, 5, TimeSpan.FromMinutes(15));
    public bool ChargeDelivery(string userId) => Charge(userId, a => a.Delivery, 5, TimeSpan.FromHours(1));
    public bool ChargeVerification(string userId) => Charge(userId, a => a.Verification, 10, TimeSpan.FromHours(1));

    public EmailChangeChallengeStatus? GetStatus(string userId)
    {
        lock (sync)
        {
            if (!accounts.TryGetValue(userId, out var account) ||
                account.Challenge is not { Active: true } challenge ||
                challenge.Expires <= clock.GetUtcNow()) return null;
            return new(challenge.Data.Id, challenge.Data.Email, challenge.Expires, account.ResendAfter);
        }
    }

    private bool Charge(string userId, Func<Account, Window> select, int maximum, TimeSpan period)
    {
        lock (sync)
        {
            var now = clock.GetUtcNow();
            var account = GetOrCreate(userId, now);
            if (account is null) return false;
            var window = select(account);
            if (window.Until <= now) { window.Until = now.Add(period); window.Count = 0; }
            if (window.Count >= maximum) return false;
            window.Count++;
            return true;
        }
    }

    public Issued? Issue(string userId, string currentEmail, string email, string normalizedEmail, string stamp)
    {
        lock (sync)
        {
            var now = clock.GetUtcNow();
            var account = GetOrCreate(userId, now);
            if (account is null || account.ResendAfter > now || account.Challenge?.Claimed == true) return null;
            var id = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
            var code = RandomNumberGenerator.GetInt32(1_000_000).ToString("D6", System.Globalization.CultureInfo.InvariantCulture);
            var data = new ClaimData(id, currentEmail, email, normalizedEmail, stamp);
            account.Challenge = new Challenge { Data = data, Digest = Digest(userId, data, code), Expires = now.AddMinutes(10) };
            account.ResendAfter = now.AddSeconds(60);
            return new Issued(id, code, account.Challenge.Expires);
        }
    }

    public bool Activate(string userId, string id)
    {
        lock (sync)
        {
            if (!accounts.TryGetValue(userId, out var account) || account.Challenge is not { } challenge ||
                challenge.Data.Id != id || challenge.Expires <= clock.GetUtcNow() || challenge.Claimed) return false;
            challenge.Active = true;
            return true;
        }
    }

    public ClaimData? Claim(string userId, string id, string code)
    {
        lock (sync)
        {
            if (!accounts.TryGetValue(userId, out var account) || account.Challenge is not { } challenge ||
                challenge.Data.Id != id || !challenge.Active || challenge.Claimed || challenge.Expires <= clock.GetUtcNow())
                return null;
            var actual = Digest(userId, challenge.Data, code);
            if (!CryptographicOperations.FixedTimeEquals(actual, challenge.Digest))
            {
                if (++challenge.Failures >= 5) account.Challenge = null;
                return null;
            }
            challenge.Claimed = true;
            return challenge.Data;
        }
    }

    public void Consume(string userId, string id)
    {
        lock (sync)
            if (accounts.TryGetValue(userId, out var account) && account.Challenge?.Data.Id == id)
                account.Challenge = null;
    }

    public bool ClaimIsValid(string userId, string id)
    {
        lock (sync)
            return accounts.TryGetValue(userId, out var account) &&
                   account.Challenge is { Claimed: true } challenge &&
                   challenge.Data.Id == id && challenge.Expires > clock.GetUtcNow();
    }

    public bool Cancel(string userId)
    {
        lock (sync)
        {
            if (!accounts.TryGetValue(userId, out var account)) return true;
            if (account.Challenge?.Claimed == true) return false;
            account.Challenge = null;
            return true;
        }
    }

    private byte[] Digest(string userId, ClaimData data, string code)
    {
        // Length-prefixed fields avoid ambiguous bindings.
        var values = new[] { userId, data.Id, data.CurrentEmail, data.Email, data.NormalizedEmail, data.SecurityStamp, code };
        var text = string.Concat(values.Select(value => $"{value.Length}:{value}"));
        return HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(text));
    }

    private Account? GetOrCreate(string userId, DateTimeOffset now)
    {
        if (accounts.TryGetValue(userId, out var existing)) return existing;
        if (accounts.Count >= maximumEntries)
        {
            foreach (var item in accounts.Where(pair =>
                (pair.Value.Challenge is null || (!pair.Value.Challenge.Claimed && pair.Value.Challenge.Expires <= now)) &&
                pair.Value.Password.Until <= now && pair.Value.Delivery.Until <= now &&
                pair.Value.Verification.Until <= now && pair.Value.ResendAfter <= now).ToArray())
                accounts.Remove(item.Key);
        }
        if (accounts.Count >= maximumEntries) return null;
        var account = new Account();
        accounts.Add(userId, account);
        return account;
    }
}
