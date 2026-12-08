using System.Xml.Linq;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.DataProtection.Repositories;
using Microsoft.AspNetCore.DataProtection.XmlEncryption;

namespace TimeSloth.Hosting.Auth;

/// <summary>
/// Data Protection keys: in memory, per process, outside Development.
/// </summary>
/// <remarks>
/// <para>
/// The only thing protected is the pending-login cookie (<c>PendingLoginSessionCookie</c>),
/// which lives for the minutes between a password check and a mandatory password
/// change. Losing the keys therefore costs one thing: a sign-in in progress at a
/// restart has to start again. Nothing that outlives a session is protected.
/// </para>
/// <para>
/// Declared rather than left to the default, which in a container writes keys to
/// a home directory that does not survive a redeploy and logs two warnings saying
/// so — the same outcome, looking like an accident. (<c>UseEphemeralDataProtectionProvider</c>
/// is not enough: the key ring is still preloaded at startup into that directory.)
/// The keys never leave the process, so there is nothing to encrypt them against.
/// </para>
/// <para>
/// The cost: the API must run as <b>one instance</b> — a second one could not read
/// the first one's cookie (and the login throttle is in memory too). Persisting the
/// keys (database or object storage, with an encryptor) is the step that lifts it.
/// </para>
/// </remarks>
public static class DataProtectionSetup
{
    public static void AddTimeSlothDataProtection(this WebApplicationBuilder builder)
    {
        builder.Services.AddDataProtection().SetApplicationName("TimeSloth");

        if (builder.Environment.IsDevelopment()) return;

        builder.Services.Configure<KeyManagementOptions>(options =>
        {
            options.XmlRepository = new InMemoryXmlRepository();
            options.XmlEncryptor = new NullXmlEncryptor();
        });
    }

    private sealed class InMemoryXmlRepository : IXmlRepository
    {
        private readonly List<XElement> _elements = [];
        private readonly Lock _gate = new();

        public IReadOnlyCollection<XElement> GetAllElements()
        {
            lock (_gate) return _elements.Select(e => new XElement(e)).ToList();
        }

        public void StoreElement(XElement element, string friendlyName)
        {
            lock (_gate) _elements.Add(new XElement(element));
        }
    }
}
