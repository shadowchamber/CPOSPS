using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.Dynamics.Commerce.HardwareStation;
using Microsoft.Dynamics.Commerce.HardwareStation.CardPayment;
using Microsoft.Dynamics.Commerce.HardwareStation.PeripheralRequests;
using Microsoft.Dynamics.Commerce.HardwareStation.Peripherals;
using Microsoft.Dynamics.Commerce.Runtime.Handlers;
using Microsoft.Dynamics.Commerce.Runtime.Messages;
using Newtonsoft.Json.Linq;

namespace IIGCore.HardwareStation.PosTerminalWeb.Handlers
{
    /// <summary>
    /// Payment terminal → PosTerminal.Web PaymentTerminal/* routes.
    /// HandlerName matches the hardware-profile payment device name (payment convention).
    /// Must be <see cref="INamedRequestHandler"/> (sync): HWS PaymentDeviceWrapper /
    /// PeripheralLockManager casts Lock resolution to INamedRequestHandler and fails on
    /// RequestHandlerAdapter when only INamedRequestHandlerAsync is implemented.
    /// </summary>
#pragma warning disable CS0618 // INamedRequestHandler is obsolete but required by HWS Lock
    public sealed class PtwPaymentTerminalDevice : INamedRequestHandler
#pragma warning restore CS0618
    {
        private string _deviceName = PosTerminalWebConstants.PaymentTerminal;
        private string _token;
        private string _connectorName;

        /// <summary>
        /// Payment devices resolve by device name, not PeripheralType.
        /// </summary>
        public string HandlerName => PosTerminalWebConstants.PaymentTerminal;

        public IEnumerable<Type> SupportedRequestTypes => new[]
        {
            typeof(LockPaymentTerminalDeviceRequest),
            typeof(ReleasePaymentTerminalDeviceRequest),
            typeof(OpenPaymentTerminalDeviceRequest),
            typeof(ClosePaymentTerminalDeviceRequest),
            typeof(BeginTransactionPaymentTerminalDeviceRequest),
            typeof(EndTransactionPaymentTerminalDeviceRequest),
            typeof(CancelOperationPaymentTerminalDeviceRequest),
            typeof(UpdateLineItemsPaymentTerminalDeviceRequest),
            typeof(AuthorizePaymentTerminalDeviceRequest),
            typeof(CapturePaymentTerminalDeviceRequest),
            typeof(VoidPaymentTerminalDeviceRequest),
            typeof(RefundPaymentTerminalDeviceRequest),
        };

        public Response Execute(Request request)
        {
            ThrowIf.Null(request, nameof(request));
            var client = PosTerminalWebStationClient.Shared;

            switch (request)
            {
                case LockPaymentTerminalDeviceRequest lockReq:
                    _deviceName = PtwDeviceName.From(lockReq, _deviceName) ?? PosTerminalWebConstants.PaymentTerminal;
                    _token = client.PostForTokenAsync(
                        "PaymentTerminal/Lock",
                        PtwDeviceName.BodyWithDevice(_deviceName)).GetAwaiter().GetResult();
                    return new LockPaymentTerminalDeviceResponse(_token);

                case ReleasePaymentTerminalDeviceRequest _:
                case ClosePaymentTerminalDeviceRequest _:
                    client.PostAsync(
                        "PaymentTerminal/Unlock",
                        new { deviceName = _deviceName, token = _token }).GetAwaiter().GetResult();
                    _token = null;
                    return NullResponse.Instance;

                // HWS PaymentDeviceAdapter.LockDevice only AcquireLock's the peripheral — it does
                // NOT forward LockPaymentTerminalDeviceRequest to this handler. Pay sends
                // UpdateLineItems and Authorize without Open/BeginTransaction, so those requests
                // must arm SimulatorEngine themselves. Lock is idempotent.
                case OpenPaymentTerminalDeviceRequest openReq:
                    _deviceName = PtwDeviceName.From(openReq, _deviceName) ?? PosTerminalWebConstants.PaymentTerminal;
                    if (!string.IsNullOrWhiteSpace(openReq.Token))
                    {
                        _token = openReq.Token;
                    }
                    EnsureSimulatorLocked(client);
                    return NullResponse.Instance;

                case BeginTransactionPaymentTerminalDeviceRequest beginReq:
                    if (!string.IsNullOrWhiteSpace(beginReq.Token))
                    {
                        _token = beginReq.Token;
                    }
                    if (!string.IsNullOrWhiteSpace(beginReq.PaymentConnectorName))
                    {
                        _connectorName = beginReq.PaymentConnectorName;
                    }
                    EnsureSimulatorLocked(client);
                    return NullResponse.Instance;

                case EndTransactionPaymentTerminalDeviceRequest _:
                case CancelOperationPaymentTerminalDeviceRequest _:
                    return NullResponse.Instance;

                case UpdateLineItemsPaymentTerminalDeviceRequest update:
                    EnsureSimulatorLocked(client);
                    client.PostAsync(
                        "PaymentTerminal/UpdateLineItems",
                        new
                        {
                            deviceName = _deviceName,
                            token = update.Token ?? _token,
                            totalAmount = update.TotalAmount,
                            taxAmount = update.TaxAmount,
                            discountAmount = update.DiscountAmount,
                            subTotalAmount = update.SubTotalAmount,
                            lines = update.Items,
                        }).GetAwaiter().GetResult();
                    return NullResponse.Instance;

                case AuthorizePaymentTerminalDeviceRequest authorize:
                    if (!string.IsNullOrWhiteSpace(authorize.PaymentConnectorName))
                    {
                        _connectorName = authorize.PaymentConnectorName;
                    }
                    return Payment<AuthorizePaymentTerminalDeviceResponse>(
                        client,
                        "PaymentTerminal/AuthorizePayment",
                        authorize.Token,
                        authorize.Amount,
                        authorize.Currency);

                case CapturePaymentTerminalDeviceRequest capture:
                    return Payment<CapturePaymentTerminalDeviceResponse>(
                        client,
                        "PaymentTerminal/CapturePayment",
                        capture.Token,
                        capture.Amount,
                        capture.Currency);

                case RefundPaymentTerminalDeviceRequest refund:
                    return Payment<RefundPaymentTerminalDeviceResponse>(
                        client,
                        "PaymentTerminal/RefundPayment",
                        refund.Token,
                        refund.Amount,
                        refund.Currency);

                case VoidPaymentTerminalDeviceRequest voidReq:
                    return Payment<VoidPaymentTerminalDeviceResponse>(
                        client,
                        "PaymentTerminal/VoidPayment",
                        voidReq.Token,
                        voidReq.Amount,
                        voidReq.Currency);

                default:
                    throw new NotSupportedException($"Request '{request.GetType().FullName}' is not supported by {HandlerName}.");
            }
        }

        private void EnsureSimulatorLocked(PosTerminalWebStationClient client)
        {
            // Idempotent: SimulatorEngine Lock always sets PaymentLocked=true.
            client.PostAsync(
                "PaymentTerminal/Lock",
                PtwDeviceName.BodyWithDevice(_deviceName)).GetAwaiter().GetResult();
        }

        private TResponse Payment<TResponse>(
            PosTerminalWebStationClient client,
            string route,
            string token,
            decimal? amount,
            string currency)
            where TResponse : Response
        {
            EnsureSimulatorLocked(client);
            var json = client.PostAsync<JToken>(
                route,
                new
                {
                    deviceName = _deviceName,
                    token = token ?? _token,
                    amount,
                    currency,
                }).GetAwaiter().GetResult();

            var approved = json?["isApproved"]?.Value<bool?>()
                ?? json?["IsApproved"]?.Value<bool?>()
                ?? true;
            var paymentInfo = new PaymentInfo
            {
                IsApproved = approved,
                ApprovedAmount = amount ?? 0m,
                AvailableBalanceAmount = amount ?? 0m,
                CardNumberMasked = json?["cardNumberMasked"]?.ToString() ?? json?["CardNumberMasked"]?.ToString(),
                SignatureData = json?["signatureData"]?.ToString() ?? json?["SignatureData"]?.ToString(),
                // POS stores this on the tender line and sends it back as Capture PaymentPropertiesXml.
                // CardPaymentManager rejects anything that is not a payment-property array.
                PaymentSdkData = PaymentPropertiesXml(_connectorName),
                CardType = CardType.InternationalCreditCard,
            };

            return (TResponse)Activator.CreateInstance(typeof(TResponse), paymentInfo);
        }

        private static string PaymentPropertiesXml(string connectorName)
        {
            var name = string.IsNullOrWhiteSpace(connectorName) ? "TestConnector" : connectorName;
            var properties = new[]
            {
                new Microsoft.Dynamics.Retail.PaymentSDK.Portable.PaymentProperty(
                    Microsoft.Dynamics.Retail.PaymentSDK.Portable.Constants.GenericNamespace.Connector,
                    Microsoft.Dynamics.Retail.PaymentSDK.Portable.Constants.ConnectorProperties.ConnectorName,
                    name),
            };
            return Microsoft.Dynamics.Retail.PaymentSDK.Portable.PaymentProperty.ConvertPropertyArrayToXML(properties);
        }
    }
}
