using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace EFCoreTransaction.DTOs
{
    public class OrderResponseDTO
    {
        public long OrderId { get; set; }
        public string OrderNumber { get; set; } = null!;
        public string Message { get; set; } = null!;
    }
}