# 📚 Simple Auth API

A user authentication system built with ASP.NET Core 10 and Entity Framework Core 10. Designed as a backend training exercise for learning modern API development and secure authentication patterns.

## Running

`docker build -t loginbackend .`

`docker run -e ConnectionStrings__DefaultConnection="Data Source=/app/data/LoginBackend.db" -p 8080:8080 loginbackend`
