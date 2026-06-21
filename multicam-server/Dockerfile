FROM mcr.microsoft.com/dotnet/sdk:9.0

# Instalar ffmpeg
RUN apt-get update && apt-get install -y ffmpeg && rm -rf /var/lib/apt/lists/*

WORKDIR /app

# Copia o projeto
COPY . /app

RUN dotnet restore

ENV ASPNETCORE_URLS=http://+:8080

CMD ["dotnet", "run", "--urls", "http://0.0.0.0:8080"]

EXPOSE 8080/ tcp
EXPOSE 54321/ udp