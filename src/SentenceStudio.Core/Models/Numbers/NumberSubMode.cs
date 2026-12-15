
namespace SentenceStudio.Shared.Models.Numbers;

public class NumberSubMode
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string Code { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public int Phase { get; set; }
    public bool IsActive { get; set; } = true;
}
