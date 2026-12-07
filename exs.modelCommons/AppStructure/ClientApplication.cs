using System;
using System.Collections.Generic;
using System.Text;

namespace exs.modelCommons.AppStructure
{
    public class ClientApplication
    {
        public short Id { get; set; }
        public string Uid { get; set; }
        public required string Name { get; set; }
        public string? Description { get; set; }

        public DateTime LatestUpdate { get; set; }
    }
}
