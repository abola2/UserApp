using System.Security.Claims;
using LoginBackend.mapper;
using LoginBackend.model;
using LoginBackend.service;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace LoginBackend.controller;


[ApiController]
[Authorize]
[Route("api/[controller]")]
public class BookController : ControllerBase
{
    
    private readonly UserDatabase _database;
    private readonly IBookService _bookService;
    
    public BookController(UserDatabase database, BookService bookService)
    {
        _database = database;
        _bookService = bookService;
    }

    private User? CurrentUser() => _database.Users.Find(User.FindFirstValue(ClaimTypes.NameIdentifier));
    
    [HttpPost("new")]
    public IActionResult AddBook([FromBody] Book book)
    {
        var loginUser = CurrentUser();

        if (loginUser == null)
        {
            return Unauthorized("Old session");
        }

        var newBook = _bookService.AddBook(loginUser, book);
        var dto = new BookDto
        {
            Id = newBook.Uuid,
            Title = newBook.Name,
            Author = newBook.Author,
        };
        return Ok(dto);
    }
    
    [HttpGet("get")]
    public IActionResult GetBooks()
    {
        var loginUser = CurrentUser();

        if (loginUser == null)
        {
            return Unauthorized("Old session");
        }

        var books = _bookService.GetBooks(loginUser);
        var modifiedBooks = BookMapper.BooksToDto(books);
        return Ok(modifiedBooks);
    }
    
    
    [HttpPost("remove")]
    public IActionResult RemoveBook([FromBody] RemoveBook removeBook)
    {
        var loginUser = CurrentUser();

        if (loginUser == null)
        {
            return Unauthorized("Old session");
        }

        if (removeBook.Id == null)
        {
            return BadRequest("id is null");
        }
        
        var book = _bookService.GetBook(loginUser, removeBook.Id);

        _bookService.DeleteBook(loginUser, book);
        
        return Ok();
    }


    
    
    
}