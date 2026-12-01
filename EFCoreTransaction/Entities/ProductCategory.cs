using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace EFCoreTransaction.Entities
{
   // Join entity for many-to-many between Product and Category
    public class ProductCategory
    {
        public int ProductId { get; set; }
        public int CategoryId { get; set; }
        public DateTime LinkedAt { get; set; } = DateTime.UtcNow;
        // Navigation
        public Product Product { get; set; } = null!;
        public Category Category { get; set; } = null!;
    }
}