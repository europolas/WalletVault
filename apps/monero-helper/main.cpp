// WalletVault pipe adapter. All chain synchronization, output recognition,
// cache serialization and balance methods belong to the unmodified official
// wallet2. View-only: this executable has no request field or code path for a
// spend key.
#include "checkpoints/checkpoints.h"
#include "common/util.h"
#include "cryptonote_basic/cryptonote_format_utils.h"
#include "memwipe.h"
#include "misc_log_ex.h"
#include "rapidjson/document.h"
#include "rapidjson/stringbuffer.h"
#include "rapidjson/writer.h"
#include "serialization/binary_utils.h"
#include "wallet/wallet2.h"
#include <chrono>
#include <cstdio>
#include <cstring>
#include <iostream>
#include <thread>
#include <unordered_map>
#include <unordered_set>
#ifdef _WIN32
#include <io.h>
#define WV_DUP _dup
#define WV_FILENO _fileno
#define WV_FDOPEN _fdopen
#else
#include <unistd.h>
#define WV_DUP dup
#define WV_FILENO fileno
#define WV_FDOPEN fdopen
#endif
static FILE *protocol_output = nullptr;
static bool isolate_protocol() {
  const int channel = WV_DUP(WV_FILENO(stdout));
  if (channel < 0)
    return false;
  protocol_output = WV_FDOPEN(channel, "w");
  if (!protocol_output)
    return false;
#ifdef _WIN32
  const char *sink = "NUL";
#else
  const char *sink = "/dev/null";
#endif
  return freopen(sink, "w", stdout) && freopen(sink, "w", stderr);
}

using rapidjson::Value;
using Document = rapidjson::Document;
using Allocator = Document::AllocatorType;
static constexpr size_t WV_MAX_REQUEST_BYTES = 64 * 1024 * 1024;
static void require(bool ok) {
  if (!ok)
    throw std::runtime_error("Invalid official Monero adapter input or state");
}
static std::string text(const Value &value, const char *key) {
  require(value.HasMember(key) && value[key].IsString());
  return {value[key].GetString(), value[key].GetStringLength()};
}
static uint64_t number(const Value &value, const char *key,
                       uint64_t fallback = 0) {
  if (!value.HasMember(key))
    return fallback;
  require(value[key].IsUint64());
  return value[key].GetUint64();
}
static void str(Value &value, const char *key, const std::string &data,
                Allocator &a) {
  value.AddMember(Value(key, a), Value(data.data(), data.size(), a), a);
}
static void wipe_json(Value &value) {
  if (value.IsString()) {
    memwipe(const_cast<char *>(value.GetString()), value.GetStringLength());
  } else if (value.IsArray()) {
    for (auto &item : value.GetArray())
      wipe_json(item);
  } else if (value.IsObject()) {
    for (auto item = value.MemberBegin(); item != value.MemberEnd(); ++item)
      wipe_json(item->value);
  }
}
struct WipeJson {
  Value &value;
  ~WipeJson() { wipe_json(value); }
};
static void emit(const Value &value) {
  rapidjson::StringBuffer buffer;
  rapidjson::Writer<rapidjson::StringBuffer> writer(buffer);
  value.Accept(writer);
  require(fwrite(buffer.GetString(), 1, buffer.GetSize(), protocol_output) ==
              buffer.GetSize() &&
          fputc('\n', protocol_output) != EOF && fflush(protocol_output) == 0);
  memwipe(const_cast<char *>(buffer.GetString()), buffer.GetSize());
}
static std::string hex(const void *data, size_t count) {
  return epee::string_tools::buff_to_hex_nodelimer(
      std::string((const char *)data, count));
}
template <typename T> static std::string podhex(const T &value) {
  return epee::string_tools::pod_to_hex(value);
}
static std::string unhex(const std::string &data) {
  std::string bytes;
  require(data.size() <= WV_MAX_REQUEST_BYTES &&
          epee::string_tools::parse_hexstr_to_binbuff(data, bytes));
  return bytes;
}
struct Wipe {
  std::string &value;
  ~Wipe() {
    if (!value.empty())
      memwipe(&value[0], value.size());
  }
};
static std::string blob(const Value &request, const char *key) {
  if (!request.HasMember(key)) return {};
  auto encoded = text(request, key);
  Wipe wipe_encoded{encoded};
  return unhex(encoded);
}
static void progress(uint64_t height, uint64_t saved, uint64_t chain,
                     const char *phase) {
  Document e(rapidjson::kObjectType);
  auto &a = e.GetAllocator();
  str(e, "event", "monero_scan_progress", a);
  str(e, "phase", phase, a);
  e.AddMember("scan_height", height, a);
  e.AddMember("saved_height", saved, a);
  e.AddMember("chain_height", chain, a);
  emit(e);
}
struct Callback : tools::i_wallet2_callback {
  uint64_t saved = 0, chain = 0;
  std::chrono::steady_clock::time_point last = std::chrono::steady_clock::now();
  void on_reorg(uint64_t height, uint64_t, size_t) override {
    progress(height, saved, chain, "reorg");
  }
  void on_new_block(uint64_t height, const cryptonote::block &block) override {
    auto now = std::chrono::steady_clock::now();
    if (now - last >= std::chrono::milliseconds(200)) {
      progress(height + 1, saved, chain,
               block.major_version == 0 ? "headers" : "scanning");
      last = now;
    }
  }
};
// The official methods below determine which derivation recognized an output.
// This scalar offset is view-only data used by the existing signing adapter.
static crypto::secret_key offset(tools::wallet2 &wallet,
                                 const tools::wallet2::transfer_details &td) {
  const auto &keys = wallet.get_account().get_keys();
  const auto output = td.get_public_key();
  std::vector<crypto::public_key> candidates{
      wallet.get_tx_pub_key_from_received_outs(td)};
  auto extra = cryptonote::get_additional_tx_pub_keys_from_extra(td.m_tx);
  if (td.m_internal_output_index < extra.size())
    candidates.push_back(extra[td.m_internal_output_index]);
  for (const auto &public_key : candidates) {
    crypto::key_derivation derivation;
    crypto::public_key spend;
    if (!crypto::generate_key_derivation(public_key, keys.m_view_secret_key,
                                         derivation) ||
        !crypto::derive_subaddress_public_key(
            output, derivation, td.m_internal_output_index, spend) ||
        spend != wallet.get_subaddress_spend_public_key(td.m_subaddr_index))
      continue;
    crypto::secret_key value;
    crypto::derive_secret_key(derivation, td.m_internal_output_index,
                              crypto::null_skey, value);
    if (!td.m_subaddr_index.is_zero()) {
      auto sub = wallet.get_account().get_device().get_subaddress_secret_key(
          keys.m_view_secret_key, td.m_subaddr_index);
      wallet.get_account().get_device().sc_secret_add(value, value, sub);
    }
    return value;
  }
  throw std::runtime_error("Official output derivation was not reproducible");
}
static size_t import_images(tools::wallet2 &wallet, const Value &request) {
  tools::wallet2::transfer_container transfers;
  wallet.get_transfers(transfers);
  std::unordered_map<std::string, crypto::key_image> known;
  if (request.HasMember("images")) {
    require(request["images"].IsArray() && request["images"].Size() <= 50000);
    for (const auto &item : request["images"].GetArray()) {
      crypto::key_image image;
      require(epee::string_tools::hex_to_pod(text(item, "image"), image));
      require(known.emplace(text(item, "id"), image).second);
    }
  }
  std::vector<crypto::key_image> images(transfers.size());
  std::unordered_set<size_t> selected;
  for (size_t i = 0; i < transfers.size(); ++i) {
    auto id = podhex(transfers[i].m_txid) + ":" +
              std::to_string(transfers[i].m_internal_output_index);
    auto found = known.find(id);
    if (found != known.end()) {
      images[i] = found->second;
      selected.insert(i);
    }
  }
  if (!selected.empty()) {
    require(wallet.import_key_images(std::move(images), 0, selected));
  }
  return selected.size();
}
// Keep the native cache bounded during an initial history scan. Only discard
// hash prefixes ending at a checkpoint compiled into the pinned upstream
// source, and only after wallet2 has actually scanned and matched that exact
// hash. This does not advance refresh height, discard transfers or skip
// transaction scans. Both cache history operations below are official wallet2
// public methods.
static void compact_verified_history(tools::wallet2 &wallet, bool regtest) {
  auto history = wallet.export_blockchain();
  auto &offset = std::get<0>(history);
  auto &hashes = std::get<2>(history);
  size_t threshold = 32768;
#ifdef WV_MONERO_REGTEST
  if (regtest)
    threshold = 128;
#endif
  if (hashes.size() < threshold)
    return;
  cryptonote::checkpoints checkpoints;
  uint64_t anchor = 0;
#ifdef WV_MONERO_REGTEST
  if (regtest) {
    // Disposable fakechain only: exercise the same verified-history operations
    // with a synthetic checkpoint. No fakechain anchor exists in production.
    anchor = offset + hashes.size() - 64;
    require(
        checkpoints.add_checkpoint(anchor, podhex(hashes[anchor - offset])));
  } else
#endif
  {
    require(checkpoints.init_default_checkpoints(cryptonote::MAINNET));
    anchor = checkpoints.get_nearest_checkpoint_height(
        wallet.get_blockchain_current_height());
  }
  if (anchor <= offset)
    return;
  const size_t count = anchor - offset;
  require(count < hashes.size() &&
          hashes[count] == checkpoints.get_points().at(anchor));
  const uint64_t height = wallet.get_blockchain_current_height();
  hashes.erase(hashes.begin(), hashes.begin() + count);
  offset = anchor;
  wallet.import_blockchain(history);
  require(wallet.get_blockchain_current_height() == height);
}
// Deriving an owned output's scalar offset requires curve operations. The
// output public key uniquely identifies that offset for this fixed view/spend
// public pair. Reuse it only inside this helper invocation; after every
// checkpoint retain only the current transfer set, including after a reorg.
struct OutputOffsets {
  std::unordered_map<std::string, crypto::secret_key> values;
  uint64_t derivations = 0;
};
static Document checkpoint(tools::wallet2 &wallet,
                           const epee::wipeable_string &password,
                           std::string &keys_data, uint64_t chain,
                           bool regtest, OutputOffsets &offsets) {
  compact_verified_history(wallet, regtest);
  auto cache = wallet.get_cache_file_data();
  require(bool(cache));
  std::string cache_data;
  Wipe wipe_cache{cache_data};
  require(::serialization::dump_binary(*cache, cache_data));
  if (keys_data.empty()) {
    auto keys = wallet.get_keys_file_data(password, true);
    require(bool(keys) && ::serialization::dump_binary(*keys, keys_data));
  }
  tools::wallet2::transfer_container transfers;
  wallet.get_transfers(transfers);
  require(transfers.size() <= 50000);
  Document result(rapidjson::kObjectType);
  auto &a = result.GetAllocator();
  str(result, "event", "checkpoint", a);
  str(result, "cache", hex(cache_data.data(), cache_data.size()), a);
  str(result, "keys", hex(keys_data.data(), keys_data.size()), a);
  result.AddMember("scan_height", wallet.get_blockchain_current_height(), a);
  result.AddMember("chain_height", chain, a);
  Value outputs(rapidjson::kArrayType);
  std::unordered_map<std::string, crypto::secret_key> current_offsets;
  current_offsets.reserve(transfers.size());
  for (const auto &td : transfers) {
    Value out(rapidjson::kObjectType);
    str(out, "txid", podhex(td.m_txid), a);
    out.AddMember("index", td.m_internal_output_index, a);
    out.AddMember("global_index", td.m_global_output_index, a);
    str(out, "key", podhex(td.get_public_key()), a);
    const auto output_key = podhex(td.get_public_key());
    const auto cached = offsets.values.find(output_key);
    auto derivation = cached == offsets.values.end() ? offset(wallet, td)
                                                   : cached->second;
    if (cached == offsets.values.end()) ++offsets.derivations;
    current_offsets.emplace(output_key, derivation);
    str(out, "offset", podhex(unwrap(unwrap(derivation))), a);
    str(out, "mask", podhex(td.m_mask), a);
    out.AddMember("amount", td.m_amount, a);
    out.AddMember("height", td.m_block_height, a);
    out.AddMember("unlock_time", td.m_tx.unlock_time, a);
    out.AddMember("account", td.m_subaddr_index.major, a);
    out.AddMember("subaddress", td.m_subaddr_index.minor, a);
    out.AddMember("coinbase",
                  td.m_tx.vin.size() == 1 &&
                      td.m_tx.vin[0].type() == typeid(cryptonote::txin_gen),
                  a);
    out.AddMember("ringct", td.m_rct, a);
    outputs.PushBack(out, a);
  }
  offsets.values.swap(current_offsets);
  // Official wallet2 payment records only; never reconstruct XMR history from
  // public addresses or send private view material to an external indexer.
  Value history(rapidjson::kArrayType);
  auto add_history = [&](const crypto::hash &txid, const char *direction,
      uint64_t amount, uint64_t height, uint64_t timestamp, const char *state, bool known=true) {
    require(history.Size()<50000);
    Value item(rapidjson::kObjectType);
    str(item,"txid",podhex(txid),a);str(item,"direction",direction,a);
    str(item,"raw",known?std::to_string(amount):"unknown",a);str(item,"state",state,a);
    item.AddMember("height",height,a);item.AddMember("time",timestamp,a);
    history.PushBack(item,a);
  };
  std::list<std::pair<crypto::hash,tools::wallet2::payment_details>> incoming;
  wallet.get_payments(incoming,0);
  for(const auto &entry:incoming) {
    const auto &p=entry.second;
    add_history(p.m_tx_hash,"Received",p.m_amount,p.m_block_height,p.m_timestamp,"Confirmed");
  }
  std::list<std::pair<crypto::hash,tools::wallet2::confirmed_transfer_details>> outgoing;
  wallet.get_payments_out(outgoing,0);
  for(const auto &entry:outgoing) {
    const auto &p=entry.second;
    uint64_t amount=p.m_change<=p.m_amount_out?p.m_amount_out-p.m_change:0;
    add_history(entry.first,"Sent",amount,p.m_block_height,p.m_timestamp,"Confirmed",p.m_change!=UINT64_MAX&&p.m_change<=p.m_amount_out&&p.m_amount_out>0);
  }
  std::list<std::pair<crypto::hash,tools::wallet2::unconfirmed_transfer_details>> pending;
  wallet.get_unconfirmed_payments_out(pending);
  for(const auto &entry:pending) {
    const auto &p=entry.second;
    uint64_t amount=p.m_change<=p.m_amount_out?p.m_amount_out-p.m_change:0;
    add_history(entry.first,"Sent",amount,0,p.m_timestamp,p.m_state==tools::wallet2::unconfirmed_transfer_details::failed?"Failed":"Pending",p.m_change!=UINT64_MAX&&p.m_change<=p.m_amount_out&&p.m_amount_out>0);
  }
  rapidjson::StringBuffer history_buffer;
  rapidjson::Writer<rapidjson::StringBuffer> history_writer(history_buffer);
  history.Accept(history_writer);
  str(result,"history",std::string(history_buffer.GetString(),history_buffer.GetSize()),a);
  memwipe(const_cast<char *>(history_buffer.GetString()),history_buffer.GetSize());
  result.AddMember("outputs", outputs, a);
  return result;
}
static void scan(const Value &request) {
  const std::unordered_set<std::string> allowed{"action",
                                                "endpoint",
                                                "address",
                                                "view",
                                                "password",
                                                "restore_height",
                                                "saved_height",
                                                "budget_ms",
                                                "subaddresses",
                                                "images",
                                                "keys",
                                                "cache"
#ifdef WV_MONERO_REGTEST
                                                ,
                                                "regtest"
#endif
  };
  for (auto item = request.MemberBegin(); item != request.MemberEnd(); ++item)
    require(allowed.count(std::string(item->name.GetString(),
                                      item->name.GetStringLength())) == 1);
  const auto endpoint = text(request, "endpoint");
  require(endpoint.find("https://") == 0 ||
          endpoint.find("http://127.0.0.1:") == 0 ||
          endpoint.find("http://localhost:") == 0);
  const auto address = text(request, "address");
  auto view_text = text(request, "view");
  Wipe wipe_view{view_text};
  epee::wipeable_string view_string(view_text);
  crypto::secret_key view;
  require(view_string.hex_to_pod(unwrap(unwrap(view))));
  auto secret = text(request, "password");
  Wipe wipe_secret{secret};
  require(secret.size() == 64);
  epee::wipeable_string password(secret);
  tools::wallet2 wallet(cryptonote::MAINNET, 1, true);
  bool regtest = false;
#ifdef WV_MONERO_REGTEST
  if (request.HasMember("regtest") && request["regtest"].IsBool() &&
      request["regtest"].GetBool()) {
    require(endpoint.find("http://127.0.0.1:") == 0);
    regtest = true;
    wallet.allow_mismatched_daemon_version(true);
  }
#endif
  wallet.enable_dns(false);
  wallet.auto_refresh(false);
  wallet.set_subaddress_lookahead(1, 20);
  auto cache = blob(request, "cache"), keys = blob(request, "keys");
  Wipe wipe_cache{cache}, wipe_keys{keys};
  if (cache.empty() && keys.empty()) {
    cryptonote::address_parse_info info;
    require(cryptonote::get_account_address_from_str(info, cryptonote::MAINNET,
                                                     address) &&
            !info.is_subaddress && !info.has_payment_id);
    wallet.generate("", password, info.address, view, false);
    wallet.set_refresh_from_block_height(number(request, "restore_height"));
    wallet.explicit_refresh_from_block_height(true);
  } else {
    require(!cache.empty() && !keys.empty());
    wallet.load("", password, keys, cache);
  }
  crypto::public_key view_public;
  require(
      crypto::secret_key_to_public_key(view, view_public) &&
      view_public ==
          wallet.get_account().get_keys().m_account_address.m_view_public_key);
  require(wallet.watch_only() &&
          wallet.get_account().get_keys().m_spend_secret_key ==
              crypto::null_skey &&
          wallet.path().empty() &&
          wallet.get_account().get_public_address_str(cryptonote::MAINNET) ==
              address &&
          wallet.get_account().get_keys().m_view_secret_key == view);
  if (request.HasMember("subaddresses")) {
    require(request["subaddresses"].IsArray() &&
            request["subaddresses"].Size() <= 4096);
    for (const auto &item : request["subaddresses"].GetArray()) {
      require(item.IsArray() && item.Size() == 2 && item[0].IsUint() &&
              item[1].IsUint() && item[0].GetUint() <= 1000 &&
              item[1].GetUint() <= 1000);
      wallet.expand_subaddresses({item[0].GetUint(), item[1].GetUint()});
    }
  }
  size_t known_images = import_images(wallet, request);
  epee::net_utils::ssl_options_t ssl(
      endpoint.find("https://") == 0
          ? epee::net_utils::ssl_support_t::e_ssl_support_enabled
          : epee::net_utils::ssl_support_t::e_ssl_support_disabled);
  require(wallet.init(endpoint, boost::none, "", 0, false, ssl));
  std::string error;
  uint64_t chain = wallet.get_daemon_blockchain_height(error);
  require(error.empty() && chain > 0 &&
          wallet.get_refresh_from_block_height() <= chain);
  Callback callback;
  callback.saved = number(request, "saved_height", 0);
  callback.chain = chain;
  if (!cache.empty()) {
    require(callback.saved == wallet.get_blockchain_current_height());
  }
  struct ClearCallback {
    tools::wallet2 &wallet;
    ~ClearCallback() { wallet.callback(nullptr); }
  } clear_callback{wallet};
  wallet.callback(&callback);
  progress(std::max(wallet.get_blockchain_current_height(),
                    wallet.get_refresh_from_block_height()),
           callback.saved, chain, "ready");
  const auto started = std::chrono::steady_clock::now();
  const uint64_t budget = std::min<uint64_t>(
      90000, std::max<uint64_t>(1000, number(request, "budget_ms", 30000)));
  bool received = false;
  uint64_t fetched = 0, batch = 8192;
  uint64_t refresh_calls = 0, refresh_total_ms = 0, checkpoint_total_ms = 0, checkpoint_ack_ms = 0;
  OutputOffsets offsets;
  do {
    const auto before = wallet.get_blockchain_current_height();
    // Keep wallet2's block fetching / recognition pipeline running across a
    // larger batch. Serializing and protecting its entire cache every ~1000
    // blocks repeatedly stalls catch-up, especially on high-latency nodes.
    // This bounds only checkpoint cadence; no block or verification is skipped.
    const auto refresh_started = std::chrono::steady_clock::now();
    wallet.refresh(false, 0, fetched, received, false, true, batch);
    ++refresh_calls;
    const auto refresh_ms = std::chrono::duration_cast<std::chrono::milliseconds>(
        std::chrono::steady_clock::now() - refresh_started).count();
    refresh_total_ms += refresh_ms;
    // Bound the gap between durable checkpoints on slow/dense history, while
    // keeping wallet2's pipeline batched on a fast local daemon. No height is
    // skipped and the upstream refresh implementation is unchanged.
    if (refresh_ms > 10000) batch = std::max<uint64_t>(128, batch / 2);
    else if (refresh_ms < 2500) batch = std::min<uint64_t>(8192, batch * 2);
    // New blocks can arrive after the initial daemon-height query. The
    // checkpoint's chain bound must include blocks wallet2 actually scanned.
    chain = std::max(chain, wallet.get_blockchain_current_height());
    callback.chain = chain;
    const auto checkpoint_started = std::chrono::steady_clock::now();
    auto state = checkpoint(wallet, password, keys, chain, regtest, offsets);
    checkpoint_total_ms += std::chrono::duration_cast<std::chrono::milliseconds>(
        std::chrono::steady_clock::now() - checkpoint_started).count();
    WipeJson wipe_state{state};
    emit(state);
    const auto ack_started = std::chrono::steady_clock::now();
    std::string ack;
    require(std::getline(std::cin, ack) && ack == "saved");
    checkpoint_ack_ms += std::chrono::duration_cast<std::chrono::milliseconds>(
        std::chrono::steady_clock::now() - ack_started).count();
    callback.saved = wallet.get_blockchain_current_height();
    progress(callback.saved, callback.saved, chain,
             wallet.get_blockchain_current_height() <
                     wallet.get_refresh_from_block_height()
                 ? "headers"
                 : "saved");
    if (callback.saved >= chain || callback.saved == before)
      break;
  } while (std::chrono::steady_clock::now() - started <
           std::chrono::milliseconds(budget));
  known_images = import_images(wallet, request);
  if (known_images > 0 && wallet.get_blockchain_current_height() >= chain) {
    wallet.rescan_spent();
    const auto checkpoint_started = std::chrono::steady_clock::now();
    auto state = checkpoint(wallet, password, keys, chain, regtest, offsets);
    checkpoint_total_ms += std::chrono::duration_cast<std::chrono::milliseconds>(
        std::chrono::steady_clock::now() - checkpoint_started).count();
    WipeJson wipe_state{state};
    emit(state);
    const auto ack_started = std::chrono::steady_clock::now();
    std::string ack;
    require(std::getline(std::cin, ack) && ack == "saved");
    checkpoint_ack_ms += std::chrono::duration_cast<std::chrono::milliseconds>(
        std::chrono::steady_clock::now() - ack_started).count();
  }
  tools::wallet2::transfer_container transfers;
  wallet.get_transfers(transfers);
  size_t missing = 0;
  for (const auto &td : transfers)
    if (!td.m_key_image_known)
      missing++;
  Document result(rapidjson::kObjectType);
  auto &a = result.GetAllocator();
  result.AddMember("ok", true, a);
  str(result, "raw", std::to_string(wallet.balance_all(false)), a);
  str(result, "unlocked_raw",
      std::to_string(wallet.unlocked_balance_all(false)), a);
  result.AddMember("missing_key_images", (uint64_t)missing, a);
  result.AddMember(
      "balance_complete",
      wallet.get_blockchain_current_height() >= chain && missing == 0, a);
  result.AddMember("scan_height", wallet.get_blockchain_current_height(), a);
  result.AddMember("chain_height", chain, a);
  result.AddMember("scan_complete",
                   wallet.get_blockchain_current_height() >= chain, a);
  result.AddMember(
      "cache_chain_offset",
      static_cast<uint64_t>(std::get<0>(wallet.export_blockchain())), a);
  str(result, "engine", "official-monero-wallet2", a);
  result.AddMember("refresh_calls", refresh_calls, a);
  result.AddMember("refresh_ms", refresh_total_ms, a);
  result.AddMember("checkpoint_serialize_ms", checkpoint_total_ms, a);
  result.AddMember("checkpoint_ack_ms", checkpoint_ack_ms, a);
  result.AddMember("offset_derivations", offsets.derivations, a);
  str(result, "scan_phase",
      wallet.get_blockchain_current_height() <
              wallet.get_refresh_from_block_height()
          ? "headers"
          : "blocks",
      a);
  emit(result);
  wallet.callback(nullptr);
}
int main() {
  if (!isolate_protocol())
    return 2;
  try {
    el::Configurations silent;
    silent.setToDefault();
    silent.setGlobally(el::ConfigurationType::ToStandardOutput, "false");
    silent.setGlobally(el::ConfigurationType::ToFile, "false");
    silent.setGlobally(el::ConfigurationType::Enabled, "false");
    el::Loggers::setDefaultConfigurations(silent, true);
    tools::on_startup();
    tools::set_max_concurrency(
        std::min(8u, std::max(1u, std::thread::hardware_concurrency())));
    Document ready(rapidjson::kObjectType);
    auto &a = ready.GetAllocator();
    str(ready, "event", "ready", a);
    str(ready, "protocol", "walletvault_monero_official/1", a);
    str(ready, "upstream", "0.18.5.4", a);
    str(ready, "commit", WV_MONERO_COMMIT, a);
    emit(ready);
    std::string line;
    Wipe wipe{line};
    char c;
    while (std::cin.get(c) && c != '\n') {
      require(line.size() < WV_MAX_REQUEST_BYTES);
      line.push_back(c);
    }
    require(!line.empty());
    Document request;
    WipeJson wipe_request{request};
    request.Parse(line.data(), line.size());
    require(!request.HasParseError() && request.IsObject() &&
            text(request, "action") == "scan");
    scan(request);
    return 0;
  } catch (...) {
    fputs("{\"ok\":false,\"error\":\"Official Monero engine rejected the "
          "request or daemon state\"}\n",
          protocol_output);
    fflush(protocol_output);
    return 1;
  }
}
