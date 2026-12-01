namespace SmartFactory.MES.Models
{
    public interface IPlantEntity
    {
        string? PlantId { get; set; }
    }

    public interface IDataAuthEntity
    {
        string? CreatedByRoleId { get; set; }
        string? OrganizationUnitPath { get; set; }
    }

    public abstract class BaseEntity : IPlantEntity, IDataAuthEntity
    {
        public int Id { get; set; }
        public string? PlantId { get; set; }
        public string? CreatedByRoleId { get; set; }
        public string? OrganizationUnitPath { get; set; }
        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
        public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    }
}
