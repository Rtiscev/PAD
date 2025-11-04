using System;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;
using MongoDB.Driver;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using YoutubeDLSharp;
using Newtonsoft.Json;

namespace YtDownloader
{
    public class Job
    {
        [BsonId]
        [BsonRepresentation(BsonType.ObjectId)]
        public string Id { get; set; }
        public string YoutubeUrl { get; set; }
        public string Status { get; set; } // e.g., "Queued", "Downloading", "Downloaded", "Converting", "Complete", "Error"
        public string FilePath { get; set; }
        public string ErrorMessage { get; set; }
    }

    public class Worker : BackgroundService
    {
        private readonly ILogger<Worker> _logger;
        private IConnection _rabbitConnection;
        private IModel _rabbitChannel;
        private IMongoCollection<Job> _mongoCollection;

        public Worker(ILogger<Worker> logger)
        {
            _logger = logger;
        }

        public override Task StartAsync(CancellationToken cancellationToken)
        {
            var mongoClient = new MongoClient("mongodb://mongo:27017");
            var database = mongoClient.GetDatabase("jobs");
            _mongoCollection = database.GetCollection<Job>("jobs");

            var factory = new ConnectionFactory() { HostName = "rabbitmq", DispatchConsumersAsync = true };
            _rabbitConnection = factory.CreateConnection();
            _rabbitChannel = _rabbitConnection.CreateModel();

            _rabbitChannel.QueueDeclare(queue: "download_queue", durable: true, exclusive: false, autoDelete: false, arguments: null);
            _rabbitChannel.QueueDeclare(queue: "conversion_queue", durable: true, exclusive: false, autoDelete: false, arguments: null);

            return base.StartAsync(cancellationToken);
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            var consumer = new AsyncEventingBasicConsumer(_rabbitChannel);
            consumer.Received += async (model, ea) =>
            {
                var body = ea.Body.ToArray();
                var message = Encoding.UTF8.GetString(body);
                var job = JsonConvert.DeserializeObject<Job>(message);

                try
                {
                    await UpdateJobStatus(job.Id, "Downloading");
                    _logger.LogInformation($"Starting download for {job.YoutubeUrl}");

                    var ytdl = new YoutubeDL();
                    ytdl.YoutubeDLPath = "/usr/local/bin/yt-dlp"; // Path inside the container
                    ytdl.FFmpegPath = "/usr/bin/ffmpeg"; // Path inside the container
                    ytdl.OutputFolder = "/app/downloads";

                    var res = await ytdl.RunVideoDownload(job.YoutubeUrl);

                    if (res.Success)
                    {
                        job.FilePath = res.Data;
                        await UpdateJobStatus(job.Id, "Downloaded", job.FilePath);
                        _logger.LogInformation($"Download finished for {job.YoutubeUrl}. File at {job.FilePath}");

                        // Publish to conversion queue
                        var conversionMessage = JsonConvert.SerializeObject(job);
                        var conversionBody = Encoding.UTF8.GetBytes(conversionMessage);
                        _rabbitChannel.BasicPublish(exchange: "", routingKey: "conversion_queue", basicProperties: null, body: conversionBody);
                    }
                    else
                    {
                        var errorMessage = string.Join("\n", res.ErrorOutput);
                        await UpdateJobStatus(job.Id, "Error", errorMessage: errorMessage);
                        _logger.LogError($"Download failed for {job.YoutubeUrl}: {errorMessage}");
                    }
                }
                catch (Exception ex)
                {
                    await UpdateJobStatus(job.Id, "Error", errorMessage: ex.Message);
                    _logger.LogError(ex, $"An error occurred while processing {job.YoutubeUrl}");
                }

                _rabbitChannel.BasicAck(ea.DeliveryTag, false);
            };

            _rabbitChannel.BasicConsume(queue: "download_queue", autoAck: false, consumer: consumer);

            await Task.Delay(Timeout.Infinite, stoppingToken);
        }

        private async Task UpdateJobStatus(string jobId, string status, string filePath = null, string errorMessage = null)
        {
            var filter = Builders<Job>.Filter.Eq(j => j.Id, jobId);
            var updateBuilder = Builders<Job>.Update.Set(j => j.Status, status);
            if (filePath != null)
            {
                updateBuilder = updateBuilder.Set(j => j.FilePath, filePath);
            }
            if (errorMessage != null)
            {
                updateBuilder = updateBuilder.Set(j => j.ErrorMessage, errorMessage);
            }
            await _mongoCollection.UpdateOneAsync(filter, updateBuilder);
        }

        public override void Dispose()
        {
            _rabbitChannel.Close();
            _rabbitConnection.Close();
            base.Dispose();
        }
    }
}
