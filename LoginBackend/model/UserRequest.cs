using System.ComponentModel.DataAnnotations;

namespace LoginBackend.model;

public class UserRequest(string name, string password)
{
    [Required, StringLength(100)]
    public string Name { get; set; } = name;

    [Required, StringLength(1024)]
    public string Password { get; set; } = password;
}