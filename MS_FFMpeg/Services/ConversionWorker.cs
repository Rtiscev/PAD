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
using Newtonsoft.Json;
using System.Diagnostics;

namespace MS_FFMpeg.Services
{
    public class Job
    {
        [BsonId]
        [BsonRepresentation(BsonType.ObjectId)]
        public string Id { get; set; }
        public string YoutubeUrl { get; set; }
        public string Status { get; set; }
        public string FilePath { get; set; }
        public string ConvertedFilePath { get; set; }
        public string ErrorMessage { get; set; }
    }

    public class ConversionWorker : BackgroundService
    {
        private readonly ILogger<ConversionWorker> _logger;
        private IConnection _rabbitConnection;
        private IModel _rabbitChannel;
        private IMongoCollection<Job> _mongoCollection;

        public ConversionWorker(ILogger<ConversionWorker> logger)
        {
            _logger = logger;
            var mongoClient = new MongoClient("mongodb://mongo:27017");
            var database = mongoClient.GetDatabase("jobs");
            _mongoCollection = database.GetCollection<Job>("jobs");

            var factory = new ConnectionFactory() { HostName = "rabbitmq", DispatchConsumersAsync = true };
            _rabbitConnection = factory.CreateConnection();
            _rabbitChannel = _rabbitConnection.CreateModel();
            _rabbitChannel.QueueDeclare(queue: "conversion_queue", durable: true, exclusive: false, autoDelete: false, arguments: null);
        }

        protected override Task ExecuteAsync(CancellationToken stoppingToken)
        {
            var consumer = new AsyncEventingBasicConsumer(_rabbitChannel);
            consumer.Received += async (model, ea) =>
            {
                var body = ea.Body.ToArray();
                var message = Encoding.UTF8.GetString(body);
                var job = JsonConvert.DeserializeObject<Job>(message);

                try
                {
                    await UpdateJobStatus(job.Id, "Converting");
                    _logger.LogInformation($"Starting conversion for {job.FilePath}");

                    var outputFormat = "mp3"; // Or get from message
                    var convertedFilePath = job.FilePath.Replace(System.IO.Path.GetExtension(job.FilePath), $".{outputFormat}");

                    var ffmpegProcess = new Process
                    {
                        StartInfo =
                        {
                            FileName = "ffmpeg",
                            Arguments = $"-i \"{job.FilePath}\" \"{convertedFilePath}\"",
                            UseShellExecute = false,
                            RedirectStandardOutput = true,
                            RedirectStandardError = true,
                            CreateNoWindow = true
                        }
                    };

                    ffmpegProcess.Start();
                    await ffmpegProcess.WaitForExitAsync(stoppingToken);

                    if (ffmpegProcess.ExitCode == 0)
                    {
                        await UpdateJobStatus(job.Id, "Complete", convertedFilePath: convertedFilePath);
                        _logger.LogInformation($"Conversion finished for {job.FilePath}. File at {convertedFilePath}");
                    }
                    else
                    {
                        var error = await ffmpegProcess.StandardError.ReadToEndAsync();
                        await UpdateJobStatus(job.Id, "Error", errorMessage: error);
                        _logger.LogError($"Conversion failed for {job.FilePath}: {error}");
                    }
                }
                catch (Exception ex)
                {
                    await UpdateJobStatus(job.Id, "Error", errorMessage: ex.Message);
                    _logger.LogError(ex, $"An error occurred while converting {job.FilePath}");
                }

                _rabbitChannel.BasicAck(ea.DeliveryTag, false);
            };

            _rabbitChannel.BasicConsume(queue: "conversion_queue", autoAck: false, consumer: consumer);

            return Task.CompletedTask;
        }

        private async Task UpdateJobStatus(string jobId, string status, string convertedFilePath = null, string errorMessage = null)
        {
            var filter = Builders<Job>.Filter.Eq(j => j.Id, jobId);
            var updateBuilder = Builders<Job>.Update.Set(j => j.Status, status);
            if (convertedFilePath != null)
            {
                updateBuilder = updateBuilder.Set(j => j.ConvertedFilePath, convertedFilePath);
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
