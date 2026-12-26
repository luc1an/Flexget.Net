using YamlDotNet.RepresentationModel;

namespace FlexGet.Configuration
{
    /// <summary>Loads a YAML syntax tree without applying FlexGet plugin semantics.</summary>
    public static class YamlConfigurationReader
    {
        public static YamlStream Read(TextReader reader)
        {
            ArgumentNullException.ThrowIfNull(reader);
            var yaml = new YamlStream();
            yaml.Load(reader);
            return yaml;
        }
    }
}
