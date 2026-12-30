using System.Globalization;
using System.Xml.Linq;
using Microsoft.AspNetCore.DataProtection.Repositories;

namespace Kern.Auth.Stores;

public sealed class InMemoryDataProtectionKeyRepository : IXmlRepository
{
    private readonly Lock _gate = new();
    private readonly List<string> _order = [];
    private readonly Dictionary<string, XElement> _elements = new(StringComparer.Ordinal);

    public IReadOnlyCollection<XElement> GetAllElements()
    {
        lock (_gate)
        {
            List<XElement> snapshot = new(_order.Count);
            foreach (string key in _order)
            {
                snapshot.Add(new XElement(_elements[key]));
            }

            return snapshot.AsReadOnly();
        }
    }

    public void StoreElement(XElement element, string friendlyName)
    {
        ArgumentNullException.ThrowIfNull(element);

        string resolvedName = string.IsNullOrWhiteSpace(friendlyName)
            ? Guid.CreateVersion7().ToString("D", CultureInfo.InvariantCulture)
            : friendlyName;

        lock (_gate)
        {
            if (!_elements.ContainsKey(resolvedName))
            {
                _order.Add(resolvedName);
            }

            _elements[resolvedName] = new XElement(element);
        }
    }
}
