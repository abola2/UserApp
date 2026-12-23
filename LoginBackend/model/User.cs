using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Microsoft.EntityFrameworkCore;

namespace LoginBackend.model;

[Table("Users")]
[Index(nameof(Name), IsUnique = true)]
public class User(string name, Byte[] password, Byte[] hash)
{
    [DatabaseGenerated(DatabaseGeneratedOption.Identity)] 
    [Key]
    public String? Uuid { get; set; }
    [Required]
    public String Name { get; set; } = name;

    [Required]
    public Byte[] Password { get; set; } = password;

    [Required]
    public Byte[] Hash { get; set; } = hash;

    public ICollection<UserSession> Sessions { get; set; } = [];
    
    
}