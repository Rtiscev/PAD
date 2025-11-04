# Use the official .NET SDK image as a build environment
FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
WORKDIR /src

# Copy the project file and restore dependencies
COPY ["YtDownloader.csproj", "."]
RUN dotnet restore "./YtDownloader.csproj"

# Copy the remaining source code and build the application
COPY . .
WORKDIR "/src/."
RUN dotnet build "YtDownloader.csproj" -c Release -o /app/build

# Publish the application
FROM build AS publish
RUN dotnet publish "YtDownloader.csproj" -c Release -o /app/publish

# Final stage/image
FROM mcr.microsoft.com/dotnet/runtime:8.0 AS final
WORKDIR /app
COPY --from=publish /app/publish .

# Install Python, pip, ffmpeg and yt-dlp
RUN apt-get update && \
    apt-get install -y python3 python3-pip ffmpeg && \
    pip3 install yt-dlp

ENTRYPOINT ["dotnet", "YtDownloader.dll"]
