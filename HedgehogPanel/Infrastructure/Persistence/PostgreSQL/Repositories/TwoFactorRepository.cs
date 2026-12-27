using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using HedgehogPanel.Application.Persistence;
using HedgehogPanel.Application.Repositories;
using HedgehogPanel.Application.Services;
using HedgehogPanel.Infrastructure.Exceptions;
using Npgsql;

namespace HedgehogPanel.Infrastructure.Persistence.PostgreSQL.Repositories;

public class TwoFactorRepository : ITwoFactorRepository
{
    private readonly IDbConnectionFactory _connectionFactory;
    private readonly ISecretProtector _secrets;

    public TwoFactorRepository(IDbConnectionFactory connectionFactory, ISecretProtector secrets)
    {
        _connectionFactory = connectionFactory ?? throw new ArgumentNullException(nameof(connectionFactory));
        _secrets = secrets ?? throw new ArgumentNullException(nameof(secrets));
    }

    // Authenticated with the secret, so one copied to another account does not decrypt.
    private static string SecretContext(Guid userId) => $"users/{userId:D}/totp";

    public async Task<TwoFactorStatus?> GetStatusAsync(Guid userId, DateTimeOffset now)
    {
        using var conn = await _connectionFactory.CreateConnectionAsync();
        if (conn is not NpgsqlConnection npgsqlConn) throw new InvalidOperationException("Expected NpgsqlConnection");

        const string sql = """
            SELECT t.enabled_at,
                   (SELECT count(*) FROM user_recovery_codes r WHERE r.user_uuid = t.user_uuid),
                   w.number, w.latest
            FROM user_totp t
            CROSS JOIN LATERAL (SELECT count(*) AS number, max(failed_at) AS latest FROM user_wrong_codes
                                WHERE user_uuid = t.user_uuid AND failed_at > @after AND NOT with_old_password) w
            WHERE t.user_uuid = @user
            """;
        await using var cmd = new NpgsqlCommand(sql, npgsqlConn);
        cmd.Parameters.AddWithValue("user", userId);
        cmd.Parameters.AddWithValue("after", now - WrongCodeLimit.CountsFor);
        await using var reader = await DbExceptionGuard.ExecuteAsync(() => cmd.ExecuteReaderAsync());
        if (!await reader.ReadAsync()) return null;

        return new TwoFactorStatus(reader.GetFieldValue<DateTimeOffset>(0), (int)reader.GetInt64(1), (int)reader.GetInt64(2),
            reader.IsDBNull(3) ? null : reader.GetFieldValue<DateTimeOffset>(3));
    }

    public async Task<IReadOnlySet<Guid>> ListUsersAsync()
    {
        using var conn = await _connectionFactory.CreateConnectionAsync();
        if (conn is not NpgsqlConnection npgsqlConn) throw new InvalidOperationException("Expected NpgsqlConnection");

        await using var cmd = new NpgsqlCommand("SELECT user_uuid FROM user_totp", npgsqlConn);
        await using var reader = await DbExceptionGuard.ExecuteAsync(() => cmd.ExecuteReaderAsync());
        var users = new HashSet<Guid>();
        while (await reader.ReadAsync()) users.Add(reader.GetGuid(0));
        return users;
    }

    public async Task<int> CountSecretsAsync()
    {
        using var conn = await _connectionFactory.CreateConnectionAsync();
        if (conn is not NpgsqlConnection npgsqlConn) throw new InvalidOperationException("Expected NpgsqlConnection");

        await using var cmd = new NpgsqlCommand("SELECT count(*) FROM user_totp", npgsqlConn);
        return Convert.ToInt32(await DbExceptionGuard.ExecuteAsync(() => cmd.ExecuteScalarAsync()));
    }

    public Task<CodeCheck> CheckAsync(AccountSessionState account, TypedCode code) =>
        WithRightCodeAsync(account, code, (_, _, check) => Task.FromResult(check));

    public async Task<AccountSessionState?> EnableAsync(
        AccountSessionState account, byte[] secret, long usedStep, IReadOnlyCollection<string> recoveryCodes, NewUserSession session)
    {
        ArgumentNullException.ThrowIfNull(account);
        ArgumentNullException.ThrowIfNull(secret);
        ArgumentNullException.ThrowIfNull(recoveryCodes);
        ArgumentNullException.ThrowIfNull(session);
        if (account.TwoFactorId != null) return null;

        using var conn = await _connectionFactory.CreateConnectionAsync();
        if (conn is not NpgsqlConnection npgsqlConn) throw new InvalidOperationException("Expected NpgsqlConnection");

        await using var transaction = await npgsqlConn.BeginTransactionAsync();
        if (!await LockAsync(npgsqlConn, transaction, account)) return null;

        await ExecuteAsync(npgsqlConn, transaction,
            "INSERT INTO user_totp (user_uuid, uuid, secret, last_step, enabled_at) VALUES (@user, @id, @secret, @step, @at)",
            new NpgsqlParameter("user", account.Id),
            new NpgsqlParameter("id", Guid.NewGuid()),
            new NpgsqlParameter("secret", _secrets.Protect(Convert.ToBase64String(secret), SecretContext(account.Id))),
            new NpgsqlParameter("step", usedStep),
            new NpgsqlParameter("at", session.StartedAt));
        await StoreRecoveryCodesAsync(npgsqlConn, transaction, account.Id, recoveryCodes);
        // Whoever signed in with the password alone has not shown the second factor. That goes for the
        // addresses too: each one known would have an allowance of its own for guessing codes.
        await KnownAddressRepository.ForgetAllAsync(npgsqlConn, transaction, account.Id);
        var state = await StartOverAsync(npgsqlConn, transaction, account.Id, "two-factor authentication turned on", session);
        await transaction.CommitAsync();
        return state;
    }

    public async Task<(CodeCheck Check, AccountSessionState? State)> DisableAsync(AccountSessionState account, TypedCode code, NewUserSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        AccountSessionState? state = null;
        var check = await WithRightCodeAsync(account, code, async (connection, transaction, right) =>
        {
            await DeleteAsync(connection, transaction, account.Id);
            state = await StartOverAsync(connection, transaction, account.Id, "two-factor authentication turned off", session);
            return right;
        });
        return (check, state);
    }

    public Task<CodeCheck> ReplaceRecoveryCodesAsync(AccountSessionState account, TypedCode code, IReadOnlyCollection<string> recoveryCodes)
    {
        ArgumentNullException.ThrowIfNull(recoveryCodes);
        return WithRightCodeAsync(account, code, async (connection, transaction, right) =>
        {
            await StoreRecoveryCodesAsync(connection, transaction, account.Id, recoveryCodes);
            return right with { RecoveryCodesLeft = recoveryCodes.Count };
        });
    }

    public async Task<bool> ResetAsync(Guid userId, string reason)
    {
        using var conn = await _connectionFactory.CreateConnectionAsync();
        if (conn is not NpgsqlConnection npgsqlConn) throw new InvalidOperationException("Expected NpgsqlConnection");

        await using var transaction = await npgsqlConn.BeginTransactionAsync();
        await LockAsync(npgsqlConn, transaction, userId);
        if (!await DeleteAsync(npgsqlConn, transaction, userId)) return false;

        await UserSessionRepository.EndAllAsync(npgsqlConn, transaction, userId, reason);
        await transaction.CommitAsync();
        return true;
    }

    public async Task ForgetWrongCodesAsync(string username)
    {
        using var conn = await _connectionFactory.CreateConnectionAsync();
        if (conn is not NpgsqlConnection npgsqlConn) throw new InvalidOperationException("Expected NpgsqlConnection");

        await ExecuteAsync(npgsqlConn, null,
            "DELETE FROM user_wrong_codes w USING users u WHERE u.uuid = w.user_uuid AND u.username = @username",
            new NpgsqlParameter("username", username));
    }

    /// <summary>
    /// Notes that the account got another password, within a transaction that has locked its row. Its
    /// wrong codes no longer mean that somebody knows the password. They still count: otherwise somebody
    /// with the password and a session could go on guessing by changing the password again and again.
    /// </summary>
    internal static Task OutdateWrongCodesAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid userId) =>
        ExecuteAsync(connection, transaction, "UPDATE user_wrong_codes SET with_old_password = true WHERE user_uuid = @user",
            new NpgsqlParameter("user", userId));

    /// <summary>
    /// Checks <paramref name="code"/> and, when it is right, runs <paramref name="then"/> in the same
    /// transaction. A wrong code is stored as such.
    /// </summary>
    private async Task<CodeCheck> WithRightCodeAsync(
        AccountSessionState account, TypedCode code, Func<NpgsqlConnection, NpgsqlTransaction, CodeCheck, Task<CodeCheck>> then)
    {
        ArgumentNullException.ThrowIfNull(account);
        ArgumentNullException.ThrowIfNull(code);
        if (account.TwoFactorId is null) return new CodeCheck(CodeOutcome.AccountChanged);

        using var conn = await _connectionFactory.CreateConnectionAsync();
        if (conn is not NpgsqlConnection npgsqlConn) throw new InvalidOperationException("Expected NpgsqlConnection");

        await using var transaction = await npgsqlConn.BeginTransactionAsync();
        if (!await LockAsync(npgsqlConn, transaction, account)) return new CodeCheck(CodeOutcome.AccountChanged);

        var check = code.RecoveryCode != null
            ? await CheckRecoveryCodeAsync(npgsqlConn, transaction, account.Id, code)
            : await CheckAppCodeAsync(npgsqlConn, transaction, account.Id, code);
        if (check.Outcome == CodeOutcome.Right) check = await then(npgsqlConn, transaction, check);
        await transaction.CommitAsync();
        return check;
    }

    private static async Task<CodeCheck> CheckRecoveryCodeAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid userId, TypedCode code)
    {
        var used = await ExecuteAsync(connection, transaction, "DELETE FROM user_recovery_codes WHERE user_uuid = @user AND code_hash = @hash",
            new NpgsqlParameter("user", userId), new NpgsqlParameter("hash", RecoveryCodes.HashOf(userId, code.RecoveryCode!)));
        if (used == 0) return new CodeCheck(CodeOutcome.Wrong, IsRecoveryCode: true);

        await ForgiveAsync(connection, transaction, userId, code.Allowances[0], code);
        await using var count = new NpgsqlCommand("SELECT count(*) FROM user_recovery_codes WHERE user_uuid = @user", connection, transaction);
        count.Parameters.AddWithValue("user", userId);
        var left = Convert.ToInt32(await DbExceptionGuard.ExecuteAsync(() => count.ExecuteScalarAsync()));
        return new CodeCheck(CodeOutcome.Right, IsRecoveryCode: true, RecoveryCodesLeft: left);
    }

    private async Task<CodeCheck> CheckAppCodeAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid userId, TypedCode code)
    {
        var failures = await ReadWrongCodesAsync(connection, transaction, userId, code.At);
        TimeSpan WaitOf(string allowance) =>
            failures.TryGetValue(allowance, out var wrong) && wrong.Latest + WrongCodeLimit.WaitAfter(wrong.Number) is var until && until > code.At
                ? until - code.At
                : TimeSpan.Zero;

        var allowance = code.Allowances.FirstOrDefault(a => WaitOf(a) == TimeSpan.Zero);
        if (allowance is null) return new CodeCheck(CodeOutcome.TooManyWrong, Wait: code.Allowances.Min(WaitOf));

        var (secret, lastStep) = await ReadSecretAsync(connection, transaction, userId);
        if (secret is null) return new CodeCheck(CodeOutcome.CannotCheck);

        var step = Totp.FindStep(secret, code.AppCode!, code.At);
        if (step > lastStep)
        {
            await ExecuteAsync(connection, transaction, "UPDATE user_totp SET last_step = @step WHERE user_uuid = @user",
                new NpgsqlParameter("step", step.Value), new NpgsqlParameter("user", userId));
            await ForgiveAsync(connection, transaction, userId, allowance, code);
            return new CodeCheck(CodeOutcome.Right);
        }

        await ExecuteAsync(connection, transaction, "DELETE FROM user_wrong_codes WHERE user_uuid = @user AND failed_at <= @expired",
            new NpgsqlParameter("user", userId), new NpgsqlParameter("expired", code.At - WrongCodeLimit.CountsFor));
        await ExecuteAsync(connection, transaction,
            "INSERT INTO user_wrong_codes (user_uuid, allowance, client, failed_at) VALUES (@user, @allowance, @client, @at)",
            new NpgsqlParameter("user", userId), new NpgsqlParameter("allowance", allowance),
            new NpgsqlParameter("client", code.Client), new NpgsqlParameter("at", code.At));
        failures = await ReadWrongCodesAsync(connection, transaction, userId, code.At);
        return new CodeCheck(step is null ? CodeOutcome.Wrong : CodeOutcome.AlreadyUsed, Wait: code.Allowances.Min(WaitOf), Allowance: allowance);
    }

    private static async Task<Dictionary<string, (int Number, DateTimeOffset Latest)>> ReadWrongCodesAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid userId, DateTimeOffset now)
    {
        await using var cmd = new NpgsqlCommand(
            "SELECT allowance, count(*), max(failed_at) FROM user_wrong_codes WHERE user_uuid = @user AND failed_at > @after GROUP BY allowance",
            connection, transaction);
        cmd.Parameters.AddWithValue("user", userId);
        cmd.Parameters.AddWithValue("after", now - WrongCodeLimit.CountsFor);
        await using var reader = await DbExceptionGuard.ExecuteAsync(() => cmd.ExecuteReaderAsync());
        var wrong = new Dictionary<string, (int, DateTimeOffset)>(StringComparer.Ordinal);
        while (await reader.ReadAsync()) wrong[reader.GetString(0)] = ((int)reader.GetInt64(1), reader.GetFieldValue<DateTimeOffset>(2));
        return wrong;
    }

    /// <summary>The secret, null when it cannot be decrypted, and the step of the last accepted code.</summary>
    private async Task<(byte[]? Secret, long LastStep)> ReadSecretAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid userId)
    {
        await using var cmd = new NpgsqlCommand("SELECT secret, last_step FROM user_totp WHERE user_uuid = @user", connection, transaction);
        cmd.Parameters.AddWithValue("user", userId);
        await using var reader = await DbExceptionGuard.ExecuteAsync(() => cmd.ExecuteReaderAsync());
        // Always there: the account was compared with its row locked.
        await reader.ReadAsync();

        // Never stored in plain text, so one that is was not written by the panel.
        var stored = reader.GetString(0);
        var secret = _secrets.IsProtected(stored) ? _secrets.Unprotect(stored, SecretContext(userId)) : null;
        return (secret is null ? null : Convert.FromBase64String(secret), reader.GetInt64(1));
    }

    private static Task ForgiveAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid userId, string allowance, TypedCode code) =>
        ExecuteAsync(connection, transaction,
            "DELETE FROM user_wrong_codes WHERE user_uuid = @user AND allowance = @allowance AND client = @client AND failed_at > @after",
            new NpgsqlParameter("user", userId), new NpgsqlParameter("allowance", allowance),
            new NpgsqlParameter("client", code.Client), new NpgsqlParameter("after", code.At - WrongCodeLimit.ForgivenWithin));

    private static async Task StoreRecoveryCodesAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid userId, IReadOnlyCollection<string> codes)
    {
        await ExecuteAsync(connection, transaction, "DELETE FROM user_recovery_codes WHERE user_uuid = @user", new NpgsqlParameter("user", userId));
        await ExecuteAsync(connection, transaction, "INSERT INTO user_recovery_codes (user_uuid, code_hash) SELECT @user, unnest(@hashes)",
            new NpgsqlParameter("user", userId), new NpgsqlParameter("hashes", codes.Select(c => RecoveryCodes.HashOf(userId, c)).ToArray()));
    }

    /// <summary>Deletes everything about an account's two-factor authentication. Returns whether it was on.</summary>
    private static async Task<bool> DeleteAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid userId)
    {
        await ExecuteAsync(connection, transaction, "DELETE FROM user_recovery_codes WHERE user_uuid = @user", new NpgsqlParameter("user", userId));
        await ExecuteAsync(connection, transaction, "DELETE FROM user_wrong_codes WHERE user_uuid = @user", new NpgsqlParameter("user", userId));
        return await ExecuteAsync(connection, transaction, "DELETE FROM user_totp WHERE user_uuid = @user", new NpgsqlParameter("user", userId)) > 0;
    }

    /// <summary>Ends every session of the account, starts the one that goes on and reads what it depends on.</summary>
    private static async Task<AccountSessionState?> StartOverAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid userId, string reason, NewUserSession session)
    {
        await UserSessionRepository.EndAllAsync(connection, transaction, userId, reason);
        await UserSessionRepository.InsertAsync(connection, transaction, session);
        return await AccountRepository.ReadSessionStateAsync(connection, transaction, userId);
    }

    /// <summary>Locks the account's row and says whether the account is still as <paramref name="account"/> says.</summary>
    private static async Task<bool> LockAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, AccountSessionState account)
    {
        await LockAsync(connection, transaction, account.Id);
        // A statement of its own: one that waited for the lock would still see what was there before.
        var current = await AccountRepository.ReadSessionStateAsync(connection, transaction, account.Id);
        return current != null && SessionStamp.Matches(SessionStamp.Of(account), current);
    }

    /// <summary>Of everything that depends on the account's row, or changes it, only one goes on at a time.</summary>
    private static Task LockAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid userId) =>
        ExecuteAsync(connection, transaction, "SELECT 1 FROM users WHERE uuid = @user FOR NO KEY UPDATE", new NpgsqlParameter("user", userId));

    private static async Task<int> ExecuteAsync(
        NpgsqlConnection connection, NpgsqlTransaction? transaction, string sql, params NpgsqlParameter[] parameters)
    {
        await using var cmd = new NpgsqlCommand(sql, connection, transaction);
        cmd.Parameters.AddRange(parameters);
        return await DbExceptionGuard.ExecuteAsync(() => cmd.ExecuteNonQueryAsync());
    }
}
