using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Identity;

record Organization(Guid Id, string Name);
record Member(Guid Id, Guid OrganizationId, string Login, string Role, bool Active, string PasswordHash);
record Credentials(string? Login, string? Password, string? Organization);
record MemberInput(string? Login, string? Password, string? Role);
record MemberChange(string? Role, bool Active);
record Connection(Guid Id, Guid OrganizationId, string Account, DateTimeOffset CheckedAt, LiveConnectionInput Settings);
record LoadEntry(Guid Id, Guid OrganizationId, Guid? ConnectionId, string Source, string Login,
    DateTimeOffset StartedAt, DateTimeOffset? FinishedAt, string Status, int Records, string? Message);

sealed class Workspace(string path)
{
    internal const string Admin = "admin";
    internal const string Analyst = "analyst";
    internal const string Viewer = "viewer";
    internal static bool ValidRole(string? role) => role is Admin or Analyst or Viewer;
    private readonly object gate = new();
    private readonly PasswordHasher<string> passwords = new();
    private readonly State state = File.Exists(path) ? JsonSerializer.Deserialize<State>(File.ReadAllText(path))! : new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<(Guid Organization, bool Sample), ObservationStore> stores = new();

    private sealed record State
    {
        public List<Organization> Organizations { get; init; } = [];
        public List<Member> Members { get; init; } = [];
        public List<Connection> Connections { get; init; } = [];
        public List<LoadEntry> Loads { get; init; } = [];
    }

    private void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(state));
        File.Move(path + ".tmp", path, true);
    }

    public ObservationStore Observations(Guid organization, bool sample = false) => stores.GetOrAdd((organization, sample), key =>
        new ObservationStore(Path.Combine(Path.GetDirectoryName(path)!, "organizations", key.Organization.ToString("N"), key.Sample ? "samples.json" : "observations.json")));

    public Member? Find(Guid id) { lock (gate) return state.Members.Find(m => m.Id == id && m.Active); }

    public Member? Authenticate(Credentials input)
    {
        if (input.Login is not { Length: <= 80 } || input.Password is not { Length: <= 128 }) return null;
        Member? member;
        lock (gate) member = state.Members.Find(m => m.Active &&
            string.Equals(m.Login, input.Login.Trim(), StringComparison.OrdinalIgnoreCase));
        return member is not null && passwords.VerifyHashedPassword(member.Login, member.PasswordHash, input.Password)
            != PasswordVerificationResult.Failed ? member : null;
    }

    public Member Create(string? login, string? password, string role, Guid organizationId, string? organizationName = null)
    {
        login = login?.Trim();
        if (login is not { Length: >= 3 and <= 80 } || login.Any(char.IsWhiteSpace)
            || password is not { Length: >= 12 and <= 128 } || !ValidRole(role))
            throw new InvalidDataException("Укажите логин без пробелов (3–80 символов), пароль (12–128 символов) и допустимую роль.");
        var member = new Member(Guid.NewGuid(), organizationId, login, role, true, passwords.HashPassword(login, password));
        lock (gate)
        {
            if (state.Members.Any(m => string.Equals(m.Login, login, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("Этот логин уже занят.");
            if (organizationName is not null) state.Organizations.Add(new Organization(organizationId, organizationName));
            state.Members.Add(member);
            Save();
        }
        return member;
    }

    public object Profile(Member member)
    {
        lock (gate) return new { member.Login, member.Role, organization = state.Organizations.Single(o => o.Id == member.OrganizationId).Name };
    }

    public object[] Members(Guid organization)
    {
        lock (gate) return state.Members.Where(m => m.OrganizationId == organization)
            .Select(m => (object)new { m.Id, m.Login, m.Role, m.Active }).ToArray();
    }

    public bool Change(Member actor, Guid id, MemberChange change)
    {
        lock (gate)
        {
            var index = state.Members.FindIndex(m => m.Id == id && m.OrganizationId == actor.OrganizationId);
            if (index < 0) return false;
            if (id == actor.Id || !ValidRole(change.Role))
                throw new InvalidDataException("Проверьте роль. Изменять собственную роль или статус нельзя.");
            state.Members[index] = state.Members[index] with { Role = change.Role!, Active = change.Active };
            Save();
            return true;
        }
    }

    public Connection? GetConnection(Guid organization, Guid id)
    {
        lock (gate) return state.Connections.Find(c => c.Id == id && c.OrganizationId == organization);
    }

    public object[] Connections(Guid organization)
    {
        lock (gate) return state.Connections.Where(c => c.OrganizationId == organization)
            .Select(c => (object)new { c.Id, c.Account, c.CheckedAt, c.Settings.Marketplace, sample = c.Account is "Ozon · 1847632" or "Маркет · 92746185" }).ToArray();
    }

    public Connection SaveConnection(Guid organization, string account, LiveConnectionInput encrypted)
    {
        lock (gate)
        {
            var previous = state.Connections.Find(c => c.OrganizationId == organization
                && c.Account == account && c.Settings.Marketplace == encrypted.Marketplace);
            var connection = new Connection(previous?.Id ?? Guid.NewGuid(), organization, account, DateTimeOffset.UtcNow, encrypted);
            if (previous is not null) state.Connections.Remove(previous);
            state.Connections.Add(connection);
            Save();
            return connection;
        }
    }

    public bool SaveObservations(Connection connection, Observation[] rows, bool sample)
    {
        lock (gate)
        {
            if (!state.Connections.Contains(connection)) return false;
            Observations(connection.OrganizationId, sample).Merge(rows);
            return true;
        }
    }

    public bool Disconnect(Guid organization, Guid id)
    {
        lock (gate)
        {
            if (state.Connections.RemoveAll(c => c.OrganizationId == organization && c.Id == id) == 0) return false;
            Save();
            return true;
        }
    }

    public LoadEntry Begin(Member member, Guid? connectionId, string source)
    {
        var entry = new LoadEntry(Guid.NewGuid(), member.OrganizationId, connectionId, source, member.Login,
            DateTimeOffset.UtcNow, null, "receiving", 0, null);
        Update(entry);
        return entry;
    }

    public void Update(LoadEntry entry)
    {
        lock (gate)
        {
            var index = state.Loads.FindIndex(e => e.Id == entry.Id);
            if (index < 0) state.Loads.Add(entry);
            else state.Loads[index] = entry;
            Save();
        }
    }

    public object[] History(Guid organization)
    {
        lock (gate) return state.Loads.Where(e => e.OrganizationId == organization)
            .TakeLast(100).Reverse().Select(e => (object)new { e.Source, e.Login, e.StartedAt,
                e.FinishedAt, e.Status, e.Records, e.Message }).ToArray();
    }

    public void RecoverLoads()
    {
        foreach (var entry in state.Loads.Where(e => e.FinishedAt is null).ToArray())
            Update(entry with { Status = "interrupted", FinishedAt = DateTimeOffset.UtcNow,
                Message = "Сервер остановился до записи результата загрузки." });
    }

    public static Member Current(HttpContext context) => (Member)context.Items[typeof(Member)]!;

    public static async Task SignIn(HttpContext context, Member member) =>
        await context.SignInAsync(new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.NameIdentifier, member.Id.ToString())], "Cookies")));
}
