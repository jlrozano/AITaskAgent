using YamlDotNet.RepresentationModel;

namespace OddAgent.Tests;

public class PackageSmokeTests
{
    [Fact]
    public void WorkflowYaml_travels_to_the_output_folder_and_parses()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "workflow", "workflow.yaml");

        Assert.True(File.Exists(path), $"Missing {path}");

        var yaml = new YamlStream();
        using var reader = new StreamReader(path);
        yaml.Load(reader);

        Assert.NotEmpty(yaml.Documents);
    }
}
