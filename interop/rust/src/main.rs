// Cross-check against the Rust `raptorq` crate (cberner/raptorq).
// For each case written by the C# side: encode the same data with the Rust crate and compare
// every packet with the C# packets, decode from the C# repair packets alone, and write the Rust
// repair packets for the C# decoder.
use raptorq::{Decoder, Encoder, EncodingPacket, ObjectTransmissionInformation};
use std::fs;

fn main() {
    let dir = std::env::args().nth(1).expect("directory");
    let cases: usize = fs::read_to_string(format!("{dir}/cases.txt")).unwrap().trim().parse().unwrap();
    let mut all_ok = true;
    for i in 0..cases {
        let oti_bytes = fs::read(format!("{dir}/case_{i}.oti")).unwrap();
        let data = fs::read(format!("{dir}/case_{i}.data")).unwrap();
        let ours = fs::read(format!("{dir}/case_{i}.cs.pkts")).unwrap();
        let repair_per_block: u32 = fs::read_to_string(format!("{dir}/case_{i}.repair")).unwrap().trim().parse().unwrap();
        let mut oti_arr = [0u8; 12];
        oti_arr.copy_from_slice(&oti_bytes);
        let config = ObjectTransmissionInformation::deserialize(&oti_arr);
        let t = config.symbol_size() as usize;
        let packet_len = 4 + t;

        let encoder = Encoder::new(&data, config);
        let mut rust_all: Vec<u8> = Vec::new();
        let mut rust_repair: Vec<u8> = Vec::new();
        let mut symbols = 0usize;
        for block in encoder.get_block_encoders() {
            for p in block.source_packets() {
                rust_all.extend_from_slice(&p.serialize());
                symbols += 1;
            }
            for p in block.repair_packets(0, repair_per_block) {
                let s = p.serialize();
                rust_all.extend_from_slice(&s);
                rust_repair.extend_from_slice(&s);
                symbols += 1;
            }
        }
        let identical = rust_all == ours;
        let mut first_diff = String::new();
        if !identical {
            let n = rust_all.len().min(ours.len());
            let pos = (0..n).find(|&j| rust_all[j] != ours[j]).unwrap_or(n);
            first_diff = format!(" first difference at byte {} (packet {}), lengths rust={} cs={}", pos, pos / packet_len, rust_all.len(), ours.len());
        }

        // Decode with the Rust decoder from the C# repair packets only.
        let cs_repair = fs::read(format!("{dir}/case_{i}.cs.repair.pkts")).unwrap();
        let mut decoder = Decoder::new(config);
        let mut result: Option<Vec<u8>> = None;
        for chunk in cs_repair.chunks(packet_len) {
            result = decoder.decode(EncodingPacket::deserialize(chunk));
            if result.is_some() { break; }
        }
        let decoded = result.map(|r| r == data).unwrap_or(false);

        fs::write(format!("{dir}/case_{i}.rust.repair.pkts"), &rust_repair).unwrap();
        println!("case {i}: F={} T={} Z={} N={} Al={} symbols={} encode_identical={}{} rust_decodes_cs_repair={}",
            config.transfer_length(), config.symbol_size(), config.source_blocks(), config.sub_blocks(), config.symbol_alignment(),
            symbols, identical, first_diff, decoded);
        all_ok &= identical && decoded;
    }
    println!("{}", if all_ok { "RUST SIDE: ALL OK" } else { "RUST SIDE: FAILURES" });
}
