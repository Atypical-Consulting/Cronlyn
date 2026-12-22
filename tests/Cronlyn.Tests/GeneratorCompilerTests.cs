using Cronlyn.Generators;

namespace Cronlyn.Tests;

/// <summary>What the source generator asks of the compiler that loads it.</summary>
public class GeneratorCompilerTests
{
    [Fact]
    public void The_generator_loads_in_the_compiler_of_the_first_NET_10_SDK()
    {
        // A compiler refuses an analyzer built against a newer one (CS9057): the generator is skipped and the Add<Job> methods do not exist (#227).
        var compiler = typeof(JobRegistrationGenerator).Assembly.GetReferencedAssemblies().Single(a => a.Name == "Microsoft.CodeAnalysis");

        compiler.Version.ShouldBe(new Version(5, 0, 0, 0));
    }
}
