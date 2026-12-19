#include "chat.h"
#include "llama.h"
#include "json.hpp"
#include <fstream>
#include <iostream>
using json = nlohmann::json;
int main(int argc, char **argv) {
    if (argc != 3) return 2;
    llama_model_params p = llama_model_default_params(); p.vocab_only = true;
    llama_model *model = llama_model_load_from_file(argv[1], p);
    if (!model) return 3;
    auto *vocab = llama_model_get_vocab(model);
    auto tmpl = common_chat_templates_init(model, "");
    if (!tmpl) return 4;
    json cases = json::parse(std::ifstream(argv[2]));
    for (const auto & c : cases) {
        common_chat_templates_inputs in;
        in.messages = common_chat_msgs_parse_oaicompat(common_json::parse(c.at("messages").dump()));
        in.tools = common_chat_tools_parse_oaicompat(common_json::parse(c.value("tools", json::array()).dump()));
        in.tool_choice = common_chat_tool_choice_parse_oaicompat(common_json::parse("\"auto\""), in.tools);
        in.parallel_tool_calls = c.value("parallel_tool_calls", false);
        in.enable_thinking = c.value("enable_thinking", true);
        common_chat_session session(tmpl.get(), vocab, in);
        std::string prompt = session.prompt().str();
        int count = -llama_tokenize(vocab, prompt.c_str(), prompt.size(), nullptr, 0, true, true);
        std::vector<llama_token> tokens(count);
        count = llama_tokenize(vocab, prompt.c_str(), prompt.size(), tokens.data(), tokens.size(), true, true);
        std::cout << json({{"name", c.at("name")}, {"tokens", count}, {"prompt", prompt}}).dump() << std::endl;
    }
    tmpl.reset(); llama_model_free(model); return 0;
}
