namespace Shared.NamingConfigured;

// The .editorconfig beside this file wants camelCase private fields without a prefix: `count` follows it,
// `_prefixed` breaks it. Shared compiles once per target framework, so the file is analyzed twice.
public class ConfiguredFields
{
    private int count;
    private int _prefixed;

    public int Sum() => count + _prefixed;
}
