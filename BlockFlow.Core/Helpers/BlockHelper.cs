using BlockFlow.Core.Models;

namespace BlockFlow.Core.Helpers
{
    public class BlockHelper
    {
        public static List<Type> GetAllBlockTypes()
        {
            // Get all loaded assemblies, or you can limit it to your main assembly
            var assemblies = AppDomain.CurrentDomain.GetAssemblies();

            var blockTypes = assemblies
                .SelectMany(a => a.GetTypes())
                .Where(t =>
                    t.IsClass &&
                    !t.IsAbstract &&
                    t.Name != nameof(BlockBase) &&
                    typeof(BlockBase).IsAssignableFrom(t))
                .ToList();

            return blockTypes;
        }
    }
}
