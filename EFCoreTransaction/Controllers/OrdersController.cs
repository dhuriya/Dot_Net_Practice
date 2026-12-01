using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using EFCoreTransaction.Data;
using EFCoreTransaction.DTOs;
using EFCoreTransaction.Entities;
using EFCoreTransaction.Enums;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace EFCoreTransaction.Controllers
{
    [ApiController]
    [Route("api/[controller]")]
    public class OrdersController : ControllerBase
    {
        private readonly ECommerceDBContext _context;
        private readonly IServiceScopeFactory _scopeFactory;
        public OrdersController(ECommerceDBContext context, IServiceScopeFactory scopeFactory)
        {
            _context = context;
            _scopeFactory = scopeFactory;
        }
        // PLACE ORDER USING IMPLICIT TRANSACTIONS
        [HttpPost("Place")]
        public async Task<IActionResult> PlaceOrderAsync([FromBody] OrderCreateDTO dto)
        {
            try
            {
                // STEP 1: Validate incoming request body
                if (!ModelState.IsValid)
                {
                    var errors = ModelState.Values.SelectMany(v => v.Errors).Select(e => e.ErrorMessage);
                    return BadRequest(new
                    {
                        Success = false,
                        Message = "Validation failed.",
                        Details = string.Join(" | ", errors)
                    });
                }
                // STEP 2: Load Customer + Address details
                var customer = await _context.Customers.Include(c => c.Addresses)
                    .FirstOrDefaultAsync(c => c.Id == dto.CustomerId && c.IsActive == true);
                if (customer == null)
                {
                    return BadRequest(new
                    {
                        Success = false,
                        Message = "Customer not found or inactive."
                    });
                }
                // Get shipping & billing addresses from customer's saved address list
                var shippingAddress = customer.Addresses.FirstOrDefault(a =>
                    a.Id == dto.ShippingAddressId && a.IsActive == true);
                var billingAddress = customer.Addresses.FirstOrDefault(a =>
                    a.Id == dto.BillingAddressId && a.IsActive == true);
                if (shippingAddress == null || billingAddress == null)
                {
                    return BadRequest(new
                    {
                        Success = false,
                        Message = "Invalid shipping or billing address."
                    });
                }
                // STEP 3: Load all required products in ONE database call
                var productIds = dto.Items.Select(i => i.ProductId).Distinct().ToList();
                var products = await _context.Products
                    .Where(p => productIds.Contains(p.Id) && p.IsActive == true)
                    .ToListAsync();
                if (products.Count != productIds.Count)
                {
                    return BadRequest(new
                    {
                        Success = false,
                        Message = $"Some products do not exist."
                    });
                }
                // STEP 4: Validate stock & prepare OrderItem list
                decimal orderTotal = 0;
                List<OrderItem> orderItems = new();
                foreach (var dtoItem in dto.Items)
                {
                    var product = products.First(p => p.Id == dtoItem.ProductId);
                    if (product.StockQuantity < dtoItem.Quantity)
                    {
                        return BadRequest(new
                        {
                            Success = false,
                            Message = $"Insufficient stock for product: {product.Name}"
                        });
                    }
                    // Calculate price for each line item
                    var lineTotal = product.FinalPrice * dtoItem.Quantity;
                    orderTotal += lineTotal;
                    orderItems.Add(new OrderItem
                    {
                        ProductId = product.Id,
                        Quantity = (int)dtoItem.Quantity,
                        UnitPrice = product.FinalPrice,
                        TotalPrice = lineTotal
                    });
                    // Reduce stock in-memory (DB update happens during SaveChanges)
                    product.StockQuantity -= (int)dtoItem.Quantity;
                }
                // STEP 5: Build Order entity
                var order = new Order
                {
                    CustomerId = customer.Id,
                    OrderNumber = Guid.NewGuid().ToString()[..8].ToUpper(),
                    OrderDate = DateTime.UtcNow,
                    TotalAmount = orderTotal,
                    OrderStatus = OrderStatus.Pending,
                    ShippingAddress =
                        $"{shippingAddress.Line1}, {shippingAddress.City}, {shippingAddress.State}, {shippingAddress.Country}, {shippingAddress.ZipCode}",
                    BillingAddress =
                        $"{billingAddress.Line1}, {billingAddress.City}, {billingAddress.State}, {billingAddress.Country}, {billingAddress.ZipCode}"
                };
                await _context.Orders.AddAsync(order);
                // Attach order items to order
                foreach (var item in orderItems)
                {
                    item.Order = order;
                    await _context.OrderItems.AddAsync(item);
                }
                // STEP 6: Create Payment entry (initially Pending)
                var payment = new Payment
                {
                    Order = order,
                    Amount = orderTotal,
                    PaymentStatus = PaymentStatus.Pending,
                    PaymentMethod = dto.Payment.PaymentMethod,
                    TransactionId = string.IsNullOrWhiteSpace(dto.Payment.TransactionId)
                        ? Guid.NewGuid().ToString()
                        : dto.Payment.TransactionId,
                    PaymentDate = DateTime.UtcNow
                };
                await _context.Payments.AddAsync(payment);
                // STEP 7: Add initial OrderHistory (Pending → Pending)
                await _context.OrderHistories.AddAsync(new OrderHistory
                {
                    Order = order,
                    OldStatus = OrderStatus.Pending,
                    NewStatus = OrderStatus.Pending,
                    Remarks = "Order created successfully"
                });
                // STEP 8: FIRST SaveChanges() → IMPLICIT TRANSACTION #1
                await _context.SaveChangesAsync();
                // STEP 9: Update payment + order status after payment confirmation
                var oldOrderStatus = order.OrderStatus;
                payment.PaymentStatus = PaymentStatus.Paid;
                order.OrderStatus = OrderStatus.PaymentReceived;
                await _context.OrderHistories.AddAsync(new OrderHistory
                {
                    OrderId = order.Id,
                    OldStatus = oldOrderStatus,
                    NewStatus = OrderStatus.PaymentReceived,
                    Remarks = "Payment verified successfully"
                });
                // STEP 10: Teaching scenario — simulate failure
                if (dto.MakeSecondSaveFail)
                {
                    throw new Exception("Simulated failure after first SaveChanges.");
                }
                // STEP 11: SECOND SaveChanges() → IMPLICIT TRANSACTION #2
                await _context.SaveChangesAsync();
                // FINAL SUCCESS RESPONSE
                return Ok(new OrderResponseDTO
                {
                    OrderId = order.Id,
                    OrderNumber = order.OrderNumber,
                    Message = "Order placed successfully using Implicit Transaction."
                });
            }
            catch (Exception ex)
            {
                // STEP 12: Log failure details into database
                try
                {
                    var logEntry = new FailureLog
                    {
                        OrderId = null,
                        MethodName = "PlaceOrderAsync",
                        ClassName = "OrdersController",
                        ErrorMessage = ex.Message,
                        StackTrace = ex.StackTrace ?? "",
                        RequestPayload = JsonSerializer.Serialize(dto),
                        Severity = "Error",
                        CustomerId = dto.CustomerId
                    };
                    _context.FailureLogs.Add(logEntry);
                    await _context.SaveChangesAsync();
                }
                catch
                {
                    // If logging fails we never throw — avoid recursive exceptions
                }
                // STEP 13: Send error response to client
                return StatusCode(500, new
                {
                    Success = false,
                    Message = "An unexpected error occurred while placing the order.",
                    Details = ex.Message
                });
            }
        }
        // PLACE ORDER USING EXPLICIT TRANSACTION
        [HttpPost("OrderPlace")]
        public async Task<IActionResult> PlaceOrderAsyncEXPLICIT([FromBody] OrderCreateDTO dto)
        {
            // STEP 1: Validate input model before starting any DB operation
            if (!ModelState.IsValid)
            {
                var errorMessages = ModelState.Values
                    .SelectMany(v => v.Errors)
                    .Select(e => e.ErrorMessage);
                return BadRequest(new
                {
                    Success = false,
                    Message = "Validation failed.",
                    Details = string.Join(" | ", errorMessages)
                });
            }
            // STEP 2: Begin explicit transaction so all steps behave as ONE atomic unit
            using var transaction = await _context.Database.BeginTransactionAsync();
            try
            {
                // STEP 3: Load customer and their address details
                var customer = await _context.Customers
                    .Include(c => c.Addresses)
                    .FirstOrDefaultAsync(c => c.Id == dto.CustomerId && c.IsActive);
                if (customer == null)
                {
                    return BadRequest(new
                    {
                        Success = false,
                        Message = "Customer not found or inactive."
                    });
                }
                // STEP 4: Validate shipping & billing addresses
                var shippingAddress = customer.Addresses
                    .FirstOrDefault(a => a.Id == dto.ShippingAddressId && a.IsActive);
                var billingAddress = customer.Addresses
                    .FirstOrDefault(a => a.Id == dto.BillingAddressId && a.IsActive);
                if (shippingAddress == null || billingAddress == null)
                {
                    return BadRequest(new
                    {
                        Success = false,
                        Message = "Invalid shipping or billing address."
                    });
                }
                // STEP 5: Load all requested products in a single DB call
                var productIds = dto.Items.Select(i => i.ProductId).Distinct().ToList();
                var products = await _context.Products
                    .Where(p => productIds.Contains(p.Id) && p.IsActive)
                    .ToListAsync();
                if (products.Count != productIds.Count)
                {
                    return BadRequest(new
                    {
                        Success = false,
                        Message = "Invalid Products"
                    });
                }
                // STEP 6: Validate stock & build OrderItems list
                decimal orderTotal = 0;
                List<OrderItem> orderItems = new();
                foreach (var dtoItem in dto.Items)
                {
                    var product = products.First(p => p.Id == dtoItem.ProductId);
                    if (product.StockQuantity < dtoItem.Quantity)
                    {
                        return BadRequest(new
                        {
                            Success = false,
                            Message = $"Insufficient stock for product: {product.Name}"
                        });
                    }
                    var lineTotal = product.FinalPrice * dtoItem.Quantity;
                    orderTotal += lineTotal;
                    orderItems.Add(new OrderItem
                    {
                        ProductId = product.Id,
                        Quantity = (int)dtoItem.Quantity,
                        UnitPrice = product.FinalPrice,
                        TotalPrice = lineTotal
                    });
                    // Reduce inventory (actual DB update happens during SaveChanges)
                    product.StockQuantity -= (int)dtoItem.Quantity;
                }
                // STEP 7: Create Order with initial status = Pending
                var order = new Order
                {
                    CustomerId = customer.Id,
                    OrderNumber = Guid.NewGuid().ToString()[..8].ToUpper(),
                    TotalAmount = orderTotal,
                    OrderDate = DateTime.UtcNow,
                    OrderStatus = OrderStatus.Pending,
                    ShippingAddress =
                        $"{shippingAddress.Line1}, {shippingAddress.City}, {shippingAddress.State}, {shippingAddress.Country}, {shippingAddress.ZipCode}",
                    BillingAddress =
                        $"{billingAddress.Line1}, {billingAddress.City}, {billingAddress.State}, {billingAddress.Country}, {billingAddress.ZipCode}"
                };
                await _context.Orders.AddAsync(order);
                // Attach OrderItems to Order
                foreach (var item in orderItems)
                {
                    item.Order = order;
                    await _context.OrderItems.AddAsync(item);
                }
                // STEP 8: Create Payment with initial status = Pending
                var payment = new Payment
                {
                    Order = order,
                    Amount = orderTotal,
                    PaymentStatus = PaymentStatus.Pending,
                    PaymentMethod = dto.Payment.PaymentMethod,
                    TransactionId = string.IsNullOrWhiteSpace(dto.Payment.TransactionId)
                        ? Guid.NewGuid().ToString()
                        : dto.Payment.TransactionId,
                    PaymentDate = DateTime.UtcNow
                };
                await _context.Payments.AddAsync(payment);
                // STEP 9: Insert first OrderHistory entry
                await _context.OrderHistories.AddAsync(new OrderHistory
                {
                    Order = order,
                    OldStatus = OrderStatus.Pending,
                    NewStatus = OrderStatus.Pending,
                    Remarks = "Order created successfully"
                });
                // FIRST SAVE (Order + Items + Payment + History)
                await _context.SaveChangesAsync();
                // STEP 10: Simulated payment success for teaching purpose
                var oldOrderStatus = order.OrderStatus;
                payment.PaymentStatus = PaymentStatus.Paid;
                order.OrderStatus = OrderStatus.PaymentReceived;
                await _context.OrderHistories.AddAsync(new OrderHistory
                {
                    OrderId = order.Id,
                    OldStatus = oldOrderStatus,
                    NewStatus = OrderStatus.PaymentReceived,
                    Remarks = "Payment verified successfully"
                });
                // Simulated Failure
                if (dto.MakeSecondSaveFail)
                {
                    throw new Exception("Simulated failure occurred before second SaveChanges.");
                }
                // SECOND SAVE (status updates)
                await _context.SaveChangesAsync();
                // STEP 11: Commit the entire explicit transaction
                await transaction.CommitAsync();
                return Ok(new OrderResponseDTO
                {
                    OrderId = order.Id,
                    OrderNumber = order.OrderNumber,
                    Message = "Order placed successfully using Explicit Transaction."
                });
            }
            catch (Exception ex)
            {
                // STEP 12: Rollback entire workflow on ANY exception
                await transaction.RollbackAsync();
                // Dispose transaction before using another DbContext
                await transaction.DisposeAsync();
                // STEP 13: Log the exception into FailureLog table
                try
                {
                    using var scope = _scopeFactory.CreateScope();
                    var loggingContext = scope.ServiceProvider.GetRequiredService<ECommerceDBContext>();
                    var logEntry = new FailureLog
                    {
                        OrderId = null,                 // Order may not exist
                        CustomerId = dto.CustomerId,    // Helps investigation
                        ClassName = "OrdersController",
                        MethodName = "PlaceOrderAsync",
                        ErrorMessage = ex.Message,
                        StackTrace = ex.StackTrace ?? "",
                        RequestPayload = JsonSerializer.Serialize(dto),
                        Severity = "Error",
                        Environment = "Production"
                    };
                    loggingContext.FailureLogs.Add(logEntry);
                    await loggingContext.SaveChangesAsync();
                }
                catch
                {
                    // Never throw again — logging failures should never break API
                }
                return StatusCode(500, new
                {
                    Success = false,
                    Message = "Transaction failed.",
                    Details = ex.Message
                });
            }
        }
    }
}