// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.

using System.Net.Http;
using Microsoft.Extensions.Options;

namespace Microsoft.Azure.WebJobs.Extensions.DurableTask
{
    internal class DurableHttpMessageHandlerFactory : IDurableHttpMessageHandlerFactory
    {
        private readonly IOptions<DurableTaskOptions> options;
        private HttpMessageHandler httpClientHandler;

        public DurableHttpMessageHandlerFactory(IOptions<DurableTaskOptions> options = null)
        {
            this.options = options;
        }

        internal DurableHttpMessageHandlerFactory(HttpMessageHandler handler)
        {
            this.httpClientHandler = handler;
        }

        internal bool IsAutoRedirectDisabled { get; private set; }

        public HttpMessageHandler CreateHttpMessageHandler()
        {
            if (this.httpClientHandler == null)
            {
                HttpOptions httpSettings = this.options?.Value?.HttpSettings;
                this.IsAutoRedirectDisabled = httpSettings?.AllowAutoRedirect == false;
                this.httpClientHandler = new HttpClientHandler
                {
                    AllowAutoRedirect = !this.IsAutoRedirectDisabled,
                    UseCookies = httpSettings?.DisableAutomaticCookies != true,
                };
            }

            return this.httpClientHandler;
        }
    }
}
