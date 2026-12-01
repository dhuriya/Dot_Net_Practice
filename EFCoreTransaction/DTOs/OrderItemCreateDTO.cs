using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Linq;
using System.Threading.Tasks;

namespace EFCoreTransaction.DTOs
{
    public class OrderItemCreateDTO
    {
        [Required(ErrorMessage = "ProductId is required.")]
        public int ProductId { get; set; }
        [Required]
        [Range(1, 1000, ErrorMessage = "Quantity must be at least 1.")]
        public decimal Quantity { get; set; }
    }
}