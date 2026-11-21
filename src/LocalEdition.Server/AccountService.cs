using System.Security.Cryptography;
using System.Text;
using DLHH.Protocol.Auth.V1;
using DLHH.Protocol.Boot.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed class AccountService(LocalStore store, TimeProvider clock)
{
    private const int PasswordIterations = 600_000;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public RegisterResponse Register(RegisterRequest request)
    {
        if (request.RegistrationId.Length != 16)
            throw new CommandRejectedException(ResultCode.BadPayload, "Registration ID must contain exactly 16 bytes.");
        ValidateCredentials(request.Username, request.Password, registration: true);
        return store.Commit(data =>
        {
            var account = data.Accounts.SingleOrDefault(candidate =>
                string.Equals(candidate.Username, request.Username, StringComparison.Ordinal) &&
                CryptographicOperations.FixedTimeEquals(candidate.RegistrationId, request.RegistrationId.Span));
            if (account is not null)
            {
                var passwordHash = HashPassword(request.Password, account.PasswordSalt);
                var requestHash = RegistrationHash(request, passwordHash);
                CryptographicOperations.ZeroMemory(passwordHash);
                if (!CryptographicOperations.FixedTimeEquals(requestHash, Convert.FromHexString(account.RegistrationRequestHash)))
                    throw new CommandRejectedException(ResultCode.RequestConflict, "Device-and-username registration was already committed with a different password.");
            }
            else
            {
                if (data.Accounts.Any(candidate => string.Equals(candidate.Username, request.Username, StringComparison.Ordinal)))
                    throw new CommandRejectedException(ResultCode.UsernameTaken, "Registration username is already assigned.");
                var salt = RandomNumberGenerator.GetBytes(16);
                var passwordHash = HashPassword(request.Password, salt);
                account = new AccountRecord
                {
                    AccountId = data.NextAccountId,
                    Username = request.Username,
                    PasswordSalt = salt,
                    PasswordHash = passwordHash,
                    ResumeCredential = RandomNumberGenerator.GetBytes(32),
                    RegistrationId = request.RegistrationId.ToByteArray(),
                    RegistrationRequestHash = Convert.ToHexString(RegistrationHash(request, passwordHash))
                };
                data.NextAccountId = checked(data.NextAccountId + 1);
                data.Accounts.Add(account);
            }
            return new RegisterResponse
            {
                AccountId = account.AccountId,
                Ticket = IssueTicket(data, account.AccountId),
                ResumeCredential = ByteString.CopyFrom(account.ResumeCredential)
            };
        });
    }

    public LoginResponse Login(LoginRequest request)
    {
        ValidateCredentials(request.Username, request.Password, registration: false);
        var data = store.Read();
        var account = data.Accounts.SingleOrDefault(candidate => string.Equals(candidate.Username, request.Username, StringComparison.Ordinal));
        if (account is null)
            throw new CommandRejectedException(ResultCode.InvalidCredentials, "Login credentials do not identify an account.");
        var passwordHash = HashPassword(request.Password, account.PasswordSalt);
        var matches = CryptographicOperations.FixedTimeEquals(passwordHash, account.PasswordHash);
        CryptographicOperations.ZeroMemory(passwordHash);
        if (!matches)
            throw new CommandRejectedException(ResultCode.InvalidCredentials, "Login credentials do not identify an account.");
        return new LoginResponse
        {
            AccountId = account.AccountId,
            Ticket = IssueTicket(data, account.AccountId),
            ResumeCredential = ByteString.CopyFrom(account.ResumeCredential)
        };
    }

    public ResumeAccountResponse Resume(ResumeAccountRequest request)
    {
        if (request.Credential.Length != 32)
            throw new CommandRejectedException(ResultCode.BadPayload, "Resume credential must contain exactly 32 bytes.");
        var data = store.Read();
        var account = data.Accounts.SingleOrDefault(candidate =>
            CryptographicOperations.FixedTimeEquals(candidate.ResumeCredential, request.Credential.Span));
        if (account is null)
            throw new CommandRejectedException(ResultCode.InvalidCredentials, "Resume credential does not identify an account.");
        return new ResumeAccountResponse
        {
            AccountId = account.AccountId,
            Ticket = IssueTicket(data, account.AccountId),
            ResumeCredential = ByteString.CopyFrom(account.ResumeCredential)
        };
    }

    public BindAccountTicketResponse Bind(AuthTicket ticket)
    {
        if (ticket is null || ticket.Version != 1 || ticket.KeyId != 1 || ticket.AccountId == 0 ||
            ticket.Nonce.Length != 16 || ticket.Signature.Length != 32 || ticket.ExpiresAtUnix <= ticket.IssuedAtUnix)
            throw new CommandRejectedException(ResultCode.BadPayload, "Account ticket is missing required fields or uses an unsupported format.");
        var data = store.Read();
        if (!CryptographicOperations.FixedTimeEquals(SignTicket(data, ticket), ticket.Signature.Span))
            throw new CommandRejectedException(ResultCode.InvalidCredentials, "Account ticket signature is invalid.");
        var now = clock.GetUtcNow().ToUnixTimeSeconds();
        if (ticket.IssuedAtUnix > now)
            throw new CommandRejectedException(ResultCode.InvalidCredentials, "Account ticket is not yet valid.");
        if (ticket.ExpiresAtUnix <= now)
            throw new CommandRejectedException(ResultCode.SessionExpired, "Account ticket has expired.");
        if (!data.Accounts.Any(account => account.AccountId == ticket.AccountId))
            throw new CommandRejectedException(ResultCode.InvalidCredentials, "Account ticket refers to an account absent from the save.");
        return new BindAccountTicketResponse { AccountId = ticket.AccountId, ExpiresAtUnix = ticket.ExpiresAtUnix };
    }

    // The gateway supplies the identity already authenticated on this connection.
    public RefreshAccountTicketResponse Refresh(ulong accountId)
    {
        if (accountId == 0)
            throw new CommandRejectedException(ResultCode.AuthenticationRequired, "Ticket refresh requires an authenticated account.");
        var data = store.Read();
        if (!data.Accounts.Any(account => account.AccountId == accountId))
            throw new CommandRejectedException(ResultCode.InvalidCredentials, "Ticket refresh account is absent from the save.");
        return new RefreshAccountTicketResponse { Ticket = IssueTicket(data, accountId) };
    }

    private static void ValidateCredentials(string username, ByteString password, bool registration)
    {
        if (username.Length < (registration ? 6 : 1) || username.Length > (registration ? 10 : 15) ||
            !string.Equals(username, username.Trim(), StringComparison.Ordinal))
            throw new CommandRejectedException(ResultCode.InvalidUsername, "Username does not satisfy the client account input rules.");
        if (password.Length == 0)
            throw new CommandRejectedException(ResultCode.InvalidPassword, "Password must not be empty.");
        try { StrictUtf8.GetCharCount(password.Span); }
        catch (DecoderFallbackException)
        {
            throw new CommandRejectedException(ResultCode.InvalidPassword, "Password is not valid UTF-8.");
        }
    }

    private static byte[] HashPassword(ByteString password, byte[] salt) =>
        Rfc2898DeriveBytes.Pbkdf2(password.Span, salt, PasswordIterations, HashAlgorithmName.SHA256, 32);

    private static byte[] RegistrationHash(RegisterRequest request, byte[] passwordHash) =>
        SHA256.HashData(new RegisterRequest
        {
            RegistrationId = request.RegistrationId,
            Username = request.Username,
            Password = ByteString.CopyFrom(passwordHash)
        }.ToByteArray());

    private AuthTicket IssueTicket(SaveData data, ulong accountId)
    {
        var now = clock.GetUtcNow().ToUnixTimeSeconds();
        var ticket = new AuthTicket
        {
            Version = 1,
            KeyId = 1,
            AccountId = accountId,
            IssuedAtUnix = now,
            ExpiresAtUnix = checked(now + 3600),
            Nonce = ByteString.CopyFrom(RandomNumberGenerator.GetBytes(16))
        };
        ticket.Signature = ByteString.CopyFrom(SignTicket(data, ticket));
        return ticket;
    }

    private static byte[] SignTicket(SaveData data, AuthTicket ticket)
    {
        var unsigned = ticket.Clone();
        unsigned.Signature = ByteString.Empty;
        return HMACSHA256.HashData(data.TicketSigningKey, unsigned.ToByteArray());
    }
}
