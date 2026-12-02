// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using DurableTask.Core.Serializing;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Microsoft.Azure.WebJobs.Extensions.DurableTask
{
    internal sealed class RestrictedExceptionDataConverter : MessagePayloadDataConverter
    {
        private const int MaxExceptionDepth = 32;
        private const int MaxExceptionNodes = 1024;
        private const string MissingMessage = "Durable Task failed without an exception message.";
        private const string UnreadableDetails = "Durable Task exception details could not be read.";

        private static readonly (Type Type, Func<JObject, string, Exception, Exception> Create)[] SupportedExceptions =
        {
            (typeof(Exception), (_, message, inner) => new Exception(message, inner)),
            (typeof(ArgumentException), (details, message, inner) => new ArgumentException(message, ReadField(details, "ParamName"), inner)),
            (typeof(ArgumentNullException), (details, message, inner) => inner == null
                ? new ArgumentNullException(ReadField(details, "ParamName"), message)
                : new ArgumentNullException(message, inner)),
            (typeof(InvalidOperationException), (_, message, inner) => new InvalidOperationException(message, inner)),
            (typeof(TimeoutException), (_, message, inner) => new TimeoutException(message, inner)),
            (typeof(HttpRequestException), (_, message, inner) => new HttpRequestException(message, inner)),
            (typeof(FunctionFailedException), (_, message, inner) => new FunctionFailedException(message, inner)),
            (typeof(OperationErrorException), (_, message, inner) => new OperationErrorException(message, inner)),
        };

        private readonly JsonDataConverter writer;

        internal RestrictedExceptionDataConverter(JsonDataConverter writer)
            : base(new JsonSerializerSettings(), isDefault: false)
        {
            this.writer = writer;
        }

        public override string Serialize(object value) => this.writer.Serialize(value);

        public override object Deserialize(string data, Type objectType)
        {
            if (objectType != typeof(Exception))
            {
                throw new ArgumentException("Only deserialization as Exception is supported.", nameof(objectType));
            }

            return DeserializeException(data, entityExceptionType: null);
        }

        internal Exception DeserializeEntityException(string data, string exceptionType) =>
            DeserializeException(data, exceptionType);

        internal RestrictedExceptionDataConverter WithContextWriter(JsonDataConverter contextWriter)
        {
            // Without custom settings, Core's context already has its own default writer.
            return this.writer is MessagePayloadDataConverter { IsDefault: true }
                ? contextWriter as RestrictedExceptionDataConverter ?? new RestrictedExceptionDataConverter(contextWriter)
                : this;
        }

        private static Exception DeserializeException(string data, string entityExceptionType)
        {
            if (string.IsNullOrWhiteSpace(data))
            {
                return new FunctionFailedException("Durable Task failed without exception details.");
            }

            if (entityExceptionType == ResponseMessage.OutOfProcErrorType)
            {
                // This response marker does not identify a serialized CLR exception. Its result is opaque text.
                return new FunctionFailedException(data);
            }

            try
            {
                // Skip unrelated subtrees iteratively. Bound only the exception nodes we retain and traverse.
                using var text = new StringReader(data);
                using var reader = new JsonTextReader(text) { DateParseHandling = DateParseHandling.None, MaxDepth = null };
                if (!ReadNext(reader))
                {
                    return new FunctionFailedException(UnreadableDetails);
                }

                if (reader.TokenType != JsonToken.StartObject)
                {
                    string message = ReadString(reader);
                    reader.Skip();
                    return new FunctionFailedException(ReadNext(reader) ? UnreadableDetails : message ?? MissingMessage);
                }

                int remainingNodes = MaxExceptionNodes;
                var details = (JObject)ReadDetails(reader, depth: 1, ref remainingNodes);
                return ReadNext(reader)
                    ? new FunctionFailedException(UnreadableDetails)
                    : new ExceptionReader(details).Read(details, entityExceptionType);
            }
            catch (JsonReaderException)
            {
                return new FunctionFailedException(UnreadableDetails);
            }
        }

        private static JToken ReadDetails(JsonReader reader, int depth, ref int remainingNodes, bool collection = false)
        {
            if (depth > MaxExceptionDepth || remainingNodes == 0)
            {
                reader.Skip();
                return null;
            }

            remainingNodes--;
            if (collection && reader.TokenType == JsonToken.StartArray)
            {
                var causes = new JArray();
                while (ReadNext(reader) && reader.TokenType != JsonToken.EndArray)
                {
                    JToken cause = ReadDetails(reader, depth, ref remainingNodes);
                    if (cause != null)
                    {
                        causes.Add(cause);
                    }
                }

                if (reader.TokenType != JsonToken.EndArray)
                {
                    throw new JsonReaderException(UnreadableDetails);
                }

                return causes;
            }

            if (reader.TokenType != JsonToken.StartObject)
            {
                string message = ReadString(reader);
                reader.Skip();
                return !collection && message != null ? new JObject { ["Message"] = message } : null;
            }

            var details = new JObject();
            while (ReadNext(reader) && reader.TokenType != JsonToken.EndObject)
            {
                if (reader.TokenType != JsonToken.PropertyName)
                {
                    throw new JsonReaderException(UnreadableDetails);
                }

                string property = (string)reader.Value;
                if (!ReadNext(reader))
                {
                    throw new JsonReaderException(UnreadableDetails);
                }

                if (property == "$id" || property == "$ref" ||
                    (!collection && (property == "$type" ||
                        string.Equals(property, "Message", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(property, "ErrorMessage", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(property, "ParamName", StringComparison.OrdinalIgnoreCase))))
                {
                    details[property] = new JValue(ReadString(reader));
                }
                else if (collection && property == "$values" && reader.TokenType == JsonToken.StartArray)
                {
                    details[property] = ReadDetails(reader, depth, ref remainingNodes, collection: true);
                }
                else if (!collection && string.Equals(property, "InnerException", StringComparison.OrdinalIgnoreCase))
                {
                    details[property] = ReadDetails(reader, depth + 1, ref remainingNodes);
                }
                else if (!collection && string.Equals(property, "InnerExceptions", StringComparison.OrdinalIgnoreCase))
                {
                    details[property] = ReadDetails(reader, depth + 1, ref remainingNodes, collection: true);
                }

                reader.Skip();
            }

            if (reader.TokenType != JsonToken.EndObject)
            {
                throw new JsonReaderException(UnreadableDetails);
            }

            return details;
        }

        private static (string Name, string Assembly) ParseTypeName(string metadata)
        {
            if (string.IsNullOrEmpty(metadata))
            {
                return default;
            }

            // The writer uses simple assembly names; entity responses can include version and other qualifiers.
            int separator = metadata.IndexOf(',');
            if (separator < 0)
            {
                return default;
            }

            int qualifiers = metadata.IndexOf(',', separator + 1);
            string assembly = qualifiers < 0 ? metadata.Substring(separator + 1) : metadata.Substring(separator + 1, qualifiers - separator - 1);
            return (metadata.Substring(0, separator).Trim(), assembly.Trim());
        }

        private static bool MatchesType((string Name, string Assembly) metadata, Type type) =>
            string.Equals(metadata.Name, type.FullName, StringComparison.Ordinal)
            && (string.Equals(metadata.Assembly, type.Assembly.GetName().Name, StringComparison.OrdinalIgnoreCase)
                || (type.Assembly == typeof(Exception).Assembly && string.Equals(metadata.Assembly, "mscorlib", StringComparison.OrdinalIgnoreCase)));

        private static string ReadString(JToken token) => token?.Type == JTokenType.String ? (string)token : null;

        private static string ReadField(JObject details, string name) => ReadString(details.GetValue(name, StringComparison.OrdinalIgnoreCase));

        private static string ReadString(JsonReader reader) => reader.TokenType == JsonToken.String ? (string)reader.Value : null;

        private static bool ReadNext(JsonReader reader)
        {
            while (reader.Read())
            {
                if (reader.TokenType != JsonToken.Comment)
                {
                    return true;
                }
            }

            return false;
        }

        private sealed class ExceptionReader
        {
            private readonly Dictionary<string, JObject> references = new Dictionary<string, JObject>(StringComparer.Ordinal);
            private readonly HashSet<JObject> active = new HashSet<JObject>(ReferenceEqualityComparer.Instance);
            private int remainingNodes = MaxExceptionNodes;

            internal ExceptionReader(JObject root)
            {
                // Only projected exception and collection nodes can be reference targets.
                foreach (JObject details in root.DescendantsAndSelf().OfType<JObject>())
                {
                    if (ReadString(details["$id"]) is string id && !this.references.TryAdd(id, details))
                    {
                        this.references[id] = null;
                    }
                }
            }

            internal Exception Read(JObject details, string entityExceptionType = null, int depth = 1)
            {
                if (depth > MaxExceptionDepth || this.remainingNodes == 0)
                {
                    return new FunctionFailedException(MissingMessage);
                }

                this.remainingNodes--;
                if (!this.TryResolve(details, out JObject resolved) || !this.active.Add(resolved))
                {
                    return new FunctionFailedException(ReadField(details, "Message") ?? ReadField(details, "ErrorMessage") ?? MissingMessage);
                }

                try
                {
                    return this.ReadResolved(resolved, entityExceptionType, depth);
                }
                finally
                {
                    this.active.Remove(resolved);
                }
            }

            private Exception ReadResolved(JObject details, string entityExceptionType, int depth)
            {
                string message = ReadField(details, "Message") ?? ReadField(details, "ErrorMessage");
                JToken metadata = details["$type"];
                (string Name, string Assembly) entityType = ParseTypeName(entityExceptionType);
                (string Name, string Assembly) payloadType = metadata == null ? entityType : ParseTypeName(ReadString(metadata));
                JToken aggregateDetails = details.GetValue("InnerExceptions", StringComparison.OrdinalIgnoreCase);
                if (aggregateDetails is JObject envelope)
                {
                    aggregateDetails = this.TryResolve(envelope, out JObject resolved) ? resolved["$values"] : null;
                }

                bool isAggregate = MatchesExceptionType(typeof(AggregateException));
                Exception inner = null;
                if (depth < MaxExceptionDepth && this.remainingNodes > 0)
                {
                    if (aggregateDetails is JArray { Count: > 0 } causes)
                    {
                        var innerExceptions = new List<Exception>();
                        foreach (JObject cause in causes)
                        {
                            if (this.remainingNodes == 0)
                            {
                                break;
                            }

                            innerExceptions.Add(this.Read(cause, depth: depth + 1));
                        }

                        return isAggregate
                            ? new AggregateException(message, innerExceptions)
                            : new FunctionFailedException(message ?? MissingMessage, new AggregateException(innerExceptions));
                    }

                    if (details.GetValue("InnerException", StringComparison.OrdinalIgnoreCase) is JObject innerDetails)
                    {
                        inner = this.Read(innerDetails, depth: depth + 1);
                    }
                }

                if (isAggregate)
                {
                    return new AggregateException(message, inner == null ? Array.Empty<Exception>() : new[] { inner });
                }

                foreach ((Type type, Func<JObject, string, Exception, Exception> create) in SupportedExceptions)
                {
                    if (MatchesExceptionType(type))
                    {
                        return create(details, message, inner);
                    }
                }

                return new FunctionFailedException(message ?? MissingMessage, inner);

                bool MatchesExceptionType(Type type) =>
                    MatchesType(payloadType, type) && (entityExceptionType == null || MatchesType(entityType, type));
            }

            private bool TryResolve(JObject details, out JObject resolved)
            {
                resolved = details;
                int hops = 0;
                while (resolved.TryGetValue("$ref", out JToken reference))
                {
                    if (++hops > MaxExceptionDepth || ReadString(reference) is not string id ||
                        !this.references.TryGetValue(id, out resolved) || resolved == null)
                    {
                        return false;
                    }
                }

                return true;
            }
        }
    }
}
