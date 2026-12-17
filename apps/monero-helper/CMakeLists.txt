add_executable(WalletVault-Monero "${WV_MONERO_HELPER_SOURCE}/main.cpp")
target_include_directories(WalletVault-Monero PRIVATE
  "${monero_SOURCE_DIR}/src"
  "${monero_SOURCE_DIR}/contrib/epee/include"
  "${monero_SOURCE_DIR}/external/rapidjson/include"
  "${monero_SOURCE_DIR}/external/easylogging++"
  "${monero_BINARY_DIR}/generated_include")
target_link_libraries(WalletVault-Monero PRIVATE wallet rpc_base cryptonote_core cncrypto common version ${EXTRA_LIBRARIES})
target_compile_definitions(WalletVault-Monero PRIVATE WV_MONERO_COMMIT="85f036ba7019cd36f08e8a38a27c37ea7b522618")
# Only the isolated regression executable accepts fakechain consensus schedules.
add_executable(WalletVault-Monero-Test EXCLUDE_FROM_ALL "${WV_MONERO_HELPER_SOURCE}/main.cpp")
target_include_directories(WalletVault-Monero-Test PRIVATE $<TARGET_PROPERTY:WalletVault-Monero,INCLUDE_DIRECTORIES>)
target_link_libraries(WalletVault-Monero-Test PRIVATE wallet rpc_base cryptonote_core cncrypto common version ${EXTRA_LIBRARIES})
target_compile_definitions(WalletVault-Monero-Test PRIVATE WV_MONERO_REGTEST=1 WV_MONERO_COMMIT="85f036ba7019cd36f08e8a38a27c37ea7b522618")
