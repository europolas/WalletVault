# Add WalletVault's pipe adapter after the unmodified upstream project is configured.
# Configure upstream with -DCMAKE_PROJECT_monero_INCLUDE=<this file> and
# -DWV_MONERO_HELPER_SOURCE=<this directory>.
cmake_language(DEFER CALL include "${WV_MONERO_HELPER_SOURCE}/CMakeLists.txt")
