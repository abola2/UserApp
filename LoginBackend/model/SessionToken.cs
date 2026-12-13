using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace LoginBackend.model;


[Table("SessionToken")]
public class SessionToken
{
    [DatabaseGenerated(DatabaseGeneratedOption.Identity)] 
    [Key]
    public String SessionTokenId { get; set; }
    
    [Column("Token")]
    public string TokenHash { get; set; } = null!;

    [ForeignKey(nameof(User))]
    public String? Uuid { get; set; }
    
    public User? User { get; set; }
    
    public DateTimeOffset ExpirationDate { get; set; }
}